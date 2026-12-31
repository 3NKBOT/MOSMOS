using MOSMOS.Models;

namespace MOSMOS.Core.Abstractions;

/// <summary>Loads and persists the user's settings snapshot.</summary>
public interface ISettingsService
{
    /// <summary>The most recently loaded or saved settings snapshot.</summary>
    AppSettings Current { get; }

    /// <summary>
    /// Non-null when the last <see cref="InitializeAsync"/> had to recover from an unreadable or invalid settings file.
    /// The message names the backup file that was created.
    /// </summary>
    string? LastLoadWarning { get; }

    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Validates and atomically persists a new settings snapshot.</summary>
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically persists the result of applying <paramref name="transform"/> to the latest settings snapshot.
    /// Implementations should apply the transform inside their write gate so concurrent saves cannot lose updates;
    /// this default implementation (for simple test doubles) transforms <see cref="Current"/> and delegates.
    /// </summary>
    Task SaveAsync(Func<AppSettings, AppSettings> transform, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return SaveAsync(transform(Current), cancellationToken);
    }
}
