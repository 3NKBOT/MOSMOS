using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Validation;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MOSMOS.Infrastructure.Configuration;

/// <summary>
/// Persists settings atomically as JSON under the per-user MOSMOS data folder. A malformed or invalid file is
/// backed up, reported through <see cref="LastLoadWarning"/>, logged, and replaced with validated defaults.
/// </summary>
public sealed class JsonSettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    private readonly MOSMOSPaths _paths;
    private readonly AppSettings _defaults;
    private readonly ILogger<JsonSettingsService> _logger;
    private readonly ApiKeySecretStore _secretStore;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AppSettings _current;
    private string? _lastLoadWarning;

    public JsonSettingsService(
        MOSMOSPaths paths,
        IOptions<MOSMOSOptions> options,
        ILogger<JsonSettingsService> logger,
        ApiKeySecretStore? secretStore = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _secretStore = secretStore
            ?? new ApiKeySecretStore(paths, new DpapiApiKeyProtector(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ApiKeySecretStore>.Instance);

        var configured = options.Value.Settings;
        var candidate = configured is { Providers.Count: > 0 } ? configured : AppSettingsDefaults.Create();
        _defaults = Normalize(candidate);

        var issues = AppSettingsValidator.Validate(_defaults);
        if (issues.Count > 0)
        {
            throw new InvalidOperationException(
                "The default MOSMOS settings supplied by configuration are invalid. " + string.Join(" ", issues));
        }

        _current = _defaults;
    }

    public AppSettings Current => Volatile.Read(ref _current);

    public string? LastLoadWarning => Volatile.Read(ref _lastLoadWarning);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _lastLoadWarning, null);

            if (!File.Exists(_paths.SettingsFile))
            {
                Volatile.Write(ref _current, _defaults);
                _logger.LogInformation(
                    "No user settings file exists at {SettingsPath}; using configured defaults.",
                    _paths.SettingsFile);
                return;
            }

            AppSettings? loaded;
            try
            {
                var json = await File.ReadAllTextAsync(_paths.SettingsFile, cancellationToken).ConfigureAwait(false);
                loaded = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
            }
            catch (JsonException ex)
            {
                await RecoverAsync("the file is not valid JSON for the settings schema", ex, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (NotSupportedException ex)
            {
                await RecoverAsync("the file contains a value that cannot be converted", ex, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (loaded is null)
            {
                await RecoverAsync("the file does not contain a settings object", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            var merged = MergeWithDefaults(Normalize(loaded), _defaults);
            var issues = AppSettingsValidator.Validate(merged);
            if (issues.Count > 0)
            {
                await RecoverAsync("validation failed: " + string.Join(" ", issues), null, cancellationToken).ConfigureAwait(false);
                return;
            }

            merged = await MergeStoredApiKeysAsync(merged, loaded, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _current, merged);
            _logger.LogInformation("Loaded settings from {SettingsPath}.", _paths.SettingsFile);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not read settings from {SettingsPath}.", _paths.SettingsFile);
            throw new InvalidOperationException(
                $"Could not read MOSMOS settings from '{_paths.SettingsFile}': {ex.Message}",
                ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return SaveCoreAsync(_ => settings, cancellationToken);
    }

    public Task SaveAsync(Func<AppSettings, AppSettings> transform, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return SaveCoreAsync(transform, cancellationToken);
    }

    private async Task SaveCoreAsync(Func<AppSettings, AppSettings> transform, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The transform runs inside the gate against the live snapshot so a save that was
            // prepared from a stale snapshot cannot silently overwrite concurrent updates.
            var snapshot = transform(Volatile.Read(ref _current))
                ?? throw new InvalidOperationException("The settings transform returned null.");
            var normalized = Normalize(snapshot);
            AppSettingsValidator.ThrowIfInvalid(normalized, nameof(snapshot));

            // API keys go only to the DPAPI-protected secret store, never to settings.json.
            var secrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var provider in normalized.Providers)
            {
                if (!string.IsNullOrEmpty(provider.ApiKey))
                {
                    secrets[provider.Id] = provider.ApiKey;
                }
            }

            if (!string.IsNullOrEmpty(normalized.McpAccessToken))
            {
                secrets[AppSettingsDefaults.McpSecretKey] = normalized.McpAccessToken;
            }

            await _secretStore.SaveAsync(secrets, cancellationToken).ConfigureAwait(false);
            await WriteAtomicAsync(normalized, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _current, normalized);
            _logger.LogInformation("Saved settings to {SettingsPath} (API keys stored DPAPI-protected in {ApiKeysPath}).", _paths.SettingsFile, _paths.ApiKeysFile);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            _logger.LogError(ex, "Could not save settings to {SettingsPath}.", _paths.SettingsFile);
            throw new InvalidOperationException(
                $"Could not save MOSMOS settings to '{_paths.SettingsFile}': {ex.Message}",
                ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RecoverAsync(string reason, Exception? exception, CancellationToken cancellationToken)
    {
        var backupPath = $"{_paths.SettingsFile}.corrupt-{DateTimeOffset.Now:yyyyMMdd-HHmmssfff}.bak";
        File.Copy(_paths.SettingsFile, backupPath, overwrite: false);

        _logger.LogError(
            exception,
            "Settings at {SettingsPath} were rejected because {Reason}. The original was copied to {BackupPath}; defaults were restored.",
            _paths.SettingsFile,
            reason,
            backupPath);

        await WriteAtomicAsync(_defaults, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _current, _defaults);
        Volatile.Write(
            ref _lastLoadWarning,
            $"Settings could not be loaded ({reason}). A backup was saved to '{backupPath}' and defaults were restored.");
    }

    private async Task<AppSettings> MergeStoredApiKeysAsync(
        AppSettings merged,
        AppSettings loadedRaw,
        CancellationToken cancellationToken)
    {
        var stored = await _secretStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var updates = new Dictionary<string, string>(stored, StringComparer.OrdinalIgnoreCase);
        var providers = new List<ProviderConfiguration>();
        var rawProviders = (loadedRaw.Providers ?? [])
            .Where(provider => provider is not null)
            .ToDictionary(provider => provider.Id, StringComparer.OrdinalIgnoreCase);

        var migratedPlaintext = 0;
        foreach (var provider in merged.Providers)
        {
            if (!string.IsNullOrEmpty(provider.ApiKey))
            {
                // A plaintext key in settings.json (written by an older version): migrate it to the protected store.
                updates[provider.Id] = provider.ApiKey;
                providers.Add(provider);
                rawProviders.TryGetValue(provider.Id, out var raw);
                if (raw is not null && !string.IsNullOrEmpty(raw.ApiKey))
                {
                    migratedPlaintext++;
                }
            }
            else if (stored.TryGetValue(provider.Id, out var secret) && !string.IsNullOrEmpty(secret))
            {
                providers.Add(provider with { ApiKey = secret });
            }
            else
            {
                providers.Add(provider);
            }
        }

        var currentIds = new HashSet<string>(merged.Providers.Select(provider => provider.Id), StringComparer.OrdinalIgnoreCase);
        var cleaned = updates
            .Where(pair => currentIds.Contains(pair.Key) || string.Equals(pair.Key, AppSettingsDefaults.McpSecretKey, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        var mcpToken = merged.McpAccessToken;
        if (!string.IsNullOrEmpty(mcpToken))
        {
            updates[AppSettingsDefaults.McpSecretKey] = mcpToken;
            cleaned[AppSettingsDefaults.McpSecretKey] = mcpToken;
        }
        else if (stored.TryGetValue(AppSettingsDefaults.McpSecretKey, out var storedMcpToken) && !string.IsNullOrEmpty(storedMcpToken))
        {
            mcpToken = storedMcpToken;
        }

        var result = merged with { Providers = providers, McpAccessToken = mcpToken };
        if (!SecretsEqual(stored, cleaned))
        {
            await _secretStore.SaveAsync(cleaned, cancellationToken).ConfigureAwait(false);
        }

        var rawHadPlaintext = rawProviders.Values.Any(provider => !string.IsNullOrEmpty(provider.ApiKey));
        if (rawHadPlaintext)
        {
            // Rewrite settings.json without plaintext keys now that they are safely stored.
            await WriteAtomicAsync(result, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Migrated {Count} plaintext API key(s) from {SettingsPath} into the DPAPI-protected key store {ApiKeysPath}.",
                migratedPlaintext,
                _paths.SettingsFile,
                _paths.ApiKeysFile);
        }

        return result;
    }

    private static bool SecretsEqual(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private async Task WriteAtomicAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_paths.RootDirectory);
        // settings.json never receives plaintext API keys; they live only in the DPAPI-protected apikeys.json.
        var sanitized = settings with
        {
            Providers = settings.Providers.Select(provider => provider with { ApiKey = string.Empty }).ToList(),
            McpAccessToken = string.Empty,
        };
        var json = JsonSerializer.Serialize(sanitized, SerializerOptions);
        var temporaryPath = _paths.SettingsFile + ".tmp";

        await File.WriteAllTextAsync(temporaryPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
            .ConfigureAwait(false);
        File.Move(temporaryPath, _paths.SettingsFile, overwrite: true);
    }

    private static AppSettings MergeWithDefaults(AppSettings loaded, AppSettings defaults)
    {
        // Providers are never merged back from defaults: a provider the user removed must stay removed.
        var providers = loaded.Providers ?? [];
        var selectedProviderId = NullIfWhiteSpace(loaded.SelectedProviderId);
        var selectedModelId = NullIfWhiteSpace(loaded.SelectedModelId);

        if (selectedProviderId is not null
            && providers.All(provider => !string.Equals(provider.Id, selectedProviderId, StringComparison.OrdinalIgnoreCase)))
        {
            selectedProviderId = null;
            selectedModelId = null;
        }

        if (selectedProviderId is null)
        {
            var defaultSelection = NullIfWhiteSpace(defaults.SelectedProviderId);
            selectedProviderId = providers.Any(provider => string.Equals(provider.Id, defaultSelection, StringComparison.OrdinalIgnoreCase))
                ? defaultSelection
                : providers.FirstOrDefault()?.Id;
            selectedModelId = null;
        }

        return loaded with
        {
            Providers = [.. providers],
            SystemPrompt = loaded.SystemPrompt ?? string.Empty,
            SelectedProviderId = selectedProviderId,
            SelectedModelId = selectedModelId,
        };
    }

    private static AppSettings Normalize(AppSettings settings)
    {
        var providers = (settings.Providers ?? [])
            .Where(provider => provider is not null)
            .Select(provider => provider with
            {
                Id = (provider.Id ?? string.Empty).Trim(),
                DisplayName = (provider.DisplayName ?? string.Empty).Trim(),
                BaseUrl = (provider.BaseUrl ?? string.Empty).Trim(),
                ApiKey = (provider.ApiKey ?? string.Empty).Trim(),
                ReasoningEffort = AppSettingsDefaults.NormalizeReasoningEffort(provider.ReasoningEffort),
                KeepAlive = (provider.KeepAlive ?? string.Empty).Trim(),
            })
            .ToList();

        return settings with
        {
            Providers = providers,
            HiddenPresetIds = NormalizePatterns(settings.HiddenPresetIds),
            SystemPrompt = settings.SystemPrompt ?? string.Empty,
            SelectedProviderId = NullIfWhiteSpace(settings.SelectedProviderId),
            SelectedModelId = NullIfWhiteSpace(settings.SelectedModelId),
            WorkspacePath = NullIfWhiteSpace(settings.WorkspacePath),
            McpServerUrl = NullIfWhiteSpace(settings.McpServerUrl),
            McpAccessToken = (settings.McpAccessToken ?? string.Empty).Trim(),
            WebSearchProvider = AppSettingsDefaults.NormalizeWebSearchProvider(settings.WebSearchProvider),
            Theme = AppSettingsDefaults.NormalizeTheme(settings.Theme),
            InterfaceFont = AppSettingsDefaults.NormalizeInterfaceFont(settings.InterfaceFont),
            ConversationWidth = AppSettingsDefaults.NormalizeConversationWidth(settings.ConversationWidth),
            Language = AppSettingsDefaults.NormalizeLanguage(settings.Language),
            TextSize = AppSettingsDefaults.NormalizeTextSize(settings.TextSize),
            CodePreviewTheme = AppSettingsDefaults.NormalizeCodePreviewTheme(settings.CodePreviewTheme),
            SearchEndpoint = string.IsNullOrWhiteSpace(settings.SearchEndpoint)
                ? AppSettingsDefaults.DefaultSearchEndpoint
                : settings.SearchEndpoint.Trim().TrimEnd('/'),
            ToolPermissionRules = (settings.ToolPermissionRules ?? [])
                .Where(rule => rule is not null)
                .Select(rule => rule with
                {
                    Tool = (rule.Tool ?? string.Empty).Trim(),
                    PathPattern = NullIfWhiteSpace(rule.PathPattern),
                })
                .ToList(),
            AllowedCommands = NormalizePatterns(settings.AllowedCommands),
            DeniedCommands = NormalizePatterns(settings.DeniedCommands),
            ProtectedPaths = settings.ProtectedPaths is null
                ? AppSettingsDefaults.CreateDefaultProtectedPaths()
                : NormalizePatterns(settings.ProtectedPaths),
            TrustedWorkspacePaths = NormalizeTrustedPaths(settings.TrustedWorkspacePaths),
            DisabledTools = NormalizePatterns(settings.DisabledTools),
            UtilityProviderId = NullIfWhiteSpace(settings.UtilityProviderId),
            UtilityModelId = NullIfWhiteSpace(settings.UtilityModelId),
        };
    }

    private static List<string> NormalizePatterns(IEnumerable<string>? patterns) =>
        (patterns ?? [])
            .Select(pattern => pattern?.Trim() ?? string.Empty)
            .Where(pattern => pattern.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<string> NormalizeTrustedPaths(IEnumerable<string>? paths) =>
        (paths ?? [])
            .Select(path => path?.Trim() ?? string.Empty)
            .Where(path => path.Length > 0)
            .Select(path => WorkspaceTrustPolicy.TryNormalize(path) ?? path)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
