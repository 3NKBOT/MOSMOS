using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Infrastructure.Configuration;

/// <summary>Protects and unprotects a secret string. The Windows implementation uses DPAPI (CurrentUser scope).</summary>
public interface IApiKeySecretProtector
{
    string Protect(string plaintext);

    string Unprotect(string protectedValue);
}

/// <summary>
/// Windows DPAPI (CurrentUser) protection with an application-specific entropy value. Only the same Windows user on
/// this machine can decrypt the stored value; copying apikeys.json to another account or machine is useless.
/// </summary>
public sealed class DpapiApiKeyProtector : IApiKeySecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MOSMOS.ProviderApiKeys.v1");

    public string Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI API key protection is only available on Windows.");
        }

        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var protectedBytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    public string Unprotect(string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI API key protection is only available on Windows.");
        }

        var protectedBytes = Convert.FromBase64String(protectedValue);
        var bytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(bytes);
    }
}

/// <summary>
/// Persists provider API keys as DPAPI-protected values in a dedicated per-user file (<c>apikeys.json</c>), separate
/// from settings.json. settings.json never stores plaintext API keys; the in-memory settings object still carries
/// them so chat providers work unchanged.
/// </summary>
public sealed class ApiKeySecretStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly MOSMOSPaths _paths;
    private readonly IApiKeySecretProtector _protector;
    private readonly ILogger<ApiKeySecretStore> _logger;

    public ApiKeySecretStore(
        MOSMOSPaths paths,
        IApiKeySecretProtector protector,
        ILogger<ApiKeySecretStore> logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string FilePath => _paths.ApiKeysFile;

    /// <summary>Loads and decrypts stored keys. Missing, corrupt or undecryptable entries are skipped with a warning.</summary>
    public async Task<Dictionary<string, string>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_paths.ApiKeysFile))
        {
            return result;
        }

        ApiKeyFileState? state;
        try
        {
            var json = await File.ReadAllTextAsync(_paths.ApiKeysFile, cancellationToken).ConfigureAwait(false);
            state = JsonSerializer.Deserialize<ApiKeyFileState>(json, SerializerOptions);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Could not read stored API keys from {ApiKeysFile}; continuing without stored keys.", _paths.ApiKeysFile);
            return result;
        }

        if (state?.Keys is null)
        {
            return result;
        }

        foreach (var (providerId, protectedValue) in state.Keys)
        {
            if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(protectedValue))
            {
                continue;
            }

            try
            {
                var plaintext = _protector.Unprotect(protectedValue);
                if (!string.IsNullOrEmpty(plaintext))
                {
                    result[providerId.Trim()] = plaintext;
                }
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
            {
                _logger.LogWarning(ex, "Stored API key for provider {ProviderId} could not be decrypted for this Windows user; it was ignored.", providerId);
            }
        }

        return result;
    }

    /// <summary>Encrypts and atomically persists the given plaintext keys. An empty map clears stored keys.</summary>
    public async Task SaveAsync(IReadOnlyDictionary<string, string> apiKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(apiKeys);

        var protectedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (providerId, plaintext) in apiKeys)
        {
            var id = providerId?.Trim() ?? string.Empty;
            if (id.Length == 0 || string.IsNullOrEmpty(plaintext))
            {
                continue;
            }

            protectedKeys[id] = _protector.Protect(plaintext);
        }

        Directory.CreateDirectory(_paths.RootDirectory);
        var state = new ApiKeyFileState
        {
            Version = 1,
            Keys = protectedKeys.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
        };
        var json = JsonSerializer.Serialize(state, SerializerOptions);
        var temporaryPath = _paths.ApiKeysFile + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
            .ConfigureAwait(false);
        File.Move(temporaryPath, _paths.ApiKeysFile, overwrite: true);
    }

    private sealed record ApiKeyFileState
    {
        public int Version { get; init; } = 1;

        public Dictionary<string, string>? Keys { get; init; }
    }
}
