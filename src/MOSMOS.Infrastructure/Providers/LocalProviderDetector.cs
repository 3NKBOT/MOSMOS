using MOSMOS.Core.Abstractions;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Infrastructure.Providers;

/// <summary>
/// Probes the built-in local AI engines (Ollama, LM Studio, Strata) through their protocol adapters and keeps
/// auto-detected provider configurations enabled only while the engine answers. Manual providers and presets the
/// user has explicitly turned off or reconfigured are left untouched.
/// </summary>
public sealed class LocalProviderDetector : ILocalProviderDetector
{
    /// <summary>Local engine probes use a short deadline so startup is not delayed by an offline server.</summary>
    public const int ProbeTimeoutSeconds = 3;

    private readonly ISettingsService _settingsService;
    private readonly IChatProviderRegistry _providerRegistry;
    private readonly ILogger<LocalProviderDetector> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LocalProviderScanResult? _lastResult;

    public LocalProviderDetector(
        ISettingsService settingsService,
        IChatProviderRegistry providerRegistry,
        ILogger<LocalProviderDetector> logger)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _providerRegistry = providerRegistry ?? throw new ArgumentNullException(nameof(providerRegistry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public LocalProviderScanResult? LastResult => Volatile.Read(ref _lastResult);

    public async Task<LocalProviderScanResult> ScanAsync(bool applyChanges, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _settingsService.Current;
            var probes = LocalProviderPresets.All
                .Select(preset => ProbeAsync(settings, preset, cancellationToken))
                .ToArray();

            var statuses = await Task.WhenAll(probes).ConfigureAwait(false);
            var settingsChanged = false;

            if (applyChanges && settings.AutoDetectLocalProviders)
            {
                // Probe results are merged onto the freshest settings inside the settings gate, so
                // user changes made while probing are preserved instead of being overwritten.
                var (_, wouldChange) = Apply(_settingsService.Current, statuses);
                if (wouldChange)
                {
                    await _settingsService.SaveAsync(
                        current => Apply(current, statuses).Settings,
                        cancellationToken).ConfigureAwait(false);
                    settingsChanged = true;
                    _logger.LogInformation(
                        "Local AI auto-detection updated provider availability: {Summary}.",
                        Describe(statuses));
                }
            }

            var result = new LocalProviderScanResult(statuses, settingsChanged);
            Volatile.Write(ref _lastResult, result);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LocalProviderStatus> ProbeAsync(
        AppSettings settings,
        LocalProviderPreset preset,
        CancellationToken cancellationToken)
    {
        var configured = settings.Providers.FirstOrDefault(
            provider => string.Equals(provider.Id, preset.Id, StringComparison.OrdinalIgnoreCase));

        var timeoutSeconds = configured is { TimeoutSeconds: > 0 }
            ? Math.Min(configured.TimeoutSeconds, ProbeTimeoutSeconds)
            : ProbeTimeoutSeconds;
        var probe = (configured ?? LocalProviderPresets.CreateConfiguration(preset)) with
        {
            Kind = preset.Kind,
            DisplayName = preset.DisplayName,
            TimeoutSeconds = timeoutSeconds,
        };
        var isEnabled = configured?.IsEnabled ?? false;

        try
        {
            var adapter = _providerRegistry.Resolve(preset.Kind);
            var discovered = await adapter.GetModelsAsync(probe, cancellationToken).ConfigureAwait(false);
            var count = discovered?.Count(model => !string.IsNullOrWhiteSpace(model.ModelId)) ?? 0;
            _logger.LogDebug(
                "Local engine {Engine} detected at {BaseUrl} with {ModelCount} model(s).",
                preset.DisplayName,
                probe.BaseUrl,
                count);
            return new LocalProviderStatus(preset.Id, preset.DisplayName, true, count, null, isEnabled);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                "Local engine {Engine} was not detected at {BaseUrl}: {Message}",
                preset.DisplayName,
                probe.BaseUrl,
                ex.Message);
            return new LocalProviderStatus(preset.Id, preset.DisplayName, false, 0, ex.Message, isEnabled);
        }
    }

    private static (AppSettings Settings, bool Changed) Apply(
        AppSettings settings,
        IReadOnlyList<LocalProviderStatus> statuses)
    {
        var byId = statuses.ToDictionary(status => status.ProviderId, StringComparer.OrdinalIgnoreCase);
        var hidden = new HashSet<string>(settings.HiddenPresetIds ?? [], StringComparer.OrdinalIgnoreCase);
        var providers = settings.Providers.ToList();
        var changed = false;

        foreach (var preset in LocalProviderPresets.All)
        {
            if (!byId.TryGetValue(preset.Id, out var status))
            {
                continue;
            }

            var index = providers.FindIndex(
                provider => string.Equals(provider.Id, preset.Id, StringComparison.OrdinalIgnoreCase));

            if (index < 0)
            {
                if (status.IsDetected && !hidden.Contains(preset.Id))
                {
                    providers.Add(LocalProviderPresets.CreateConfiguration(preset, isEnabled: true));
                    changed = true;
                }

                continue;
            }

            var existing = providers[index];
            if (!existing.IsAutoDetected)
            {
                // The user configured or disabled this provider manually; never override that choice.
                continue;
            }

            if (existing.IsEnabled != status.IsDetected)
            {
                providers[index] = existing with { IsEnabled = status.IsDetected };
                changed = true;
            }
        }

        return changed ? (settings with { Providers = providers }, true) : (settings, false);
    }

    private static string Describe(IReadOnlyList<LocalProviderStatus> statuses) =>
        string.Join(
            ", ",
            statuses.Select(status => status.IsDetected
                ? $"{status.DisplayName} running ({status.ModelCount} model(s))"
                : $"{status.DisplayName} not detected"));
}
