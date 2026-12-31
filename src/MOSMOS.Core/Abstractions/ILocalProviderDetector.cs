using MOSMOS.Models;

namespace MOSMOS.Core.Abstractions;

/// <summary>Result of probing one local AI engine.</summary>
/// <param name="ProviderId">Provider configuration id from <see cref="LocalProviderPresets"/>.</param>
/// <param name="DisplayName">Friendly engine name.</param>
/// <param name="IsDetected">True when the engine answered its model-list request.</param>
/// <param name="ModelCount">Number of models the engine reported when detected.</param>
/// <param name="ErrorMessage">Why the probe failed, when it did.</param>
/// <param name="IsEnabled">Whether the persisted provider configuration is enabled.</param>
public sealed record LocalProviderStatus(
    string ProviderId,
    string DisplayName,
    bool IsDetected,
    int ModelCount,
    string? ErrorMessage,
    bool IsEnabled);

/// <summary>Aggregated outcome of one local engine scan.</summary>
public sealed record LocalProviderScanResult(IReadOnlyList<LocalProviderStatus> Statuses, bool SettingsChanged)
{
    public static LocalProviderScanResult Empty { get; } = new([], false);

    public int DetectedCount => Statuses.Count(status => status.IsDetected);

    public LocalProviderStatus? Find(string providerId) =>
        Statuses.FirstOrDefault(status => string.Equals(status.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Probes the built-in local AI engines (Ollama, LM Studio, Strata) and keeps auto-detected providers aligned with
/// what is actually running on this computer.
/// </summary>
public interface ILocalProviderDetector
{
    /// <summary>The most recent scan result, or null before the first scan.</summary>
    LocalProviderScanResult? LastResult { get; }

    /// <summary>
    /// Probes every configured local engine in parallel. When <paramref name="applyChanges"/> is true and
    /// <see cref="AppSettings.AutoDetectLocalProviders"/> is enabled, auto-detected providers are enabled for
    /// reachable engines and disabled for engines that are not running, then the updated settings snapshot is saved.
    /// </summary>
    Task<LocalProviderScanResult> ScanAsync(bool applyChanges, CancellationToken cancellationToken = default);
}
