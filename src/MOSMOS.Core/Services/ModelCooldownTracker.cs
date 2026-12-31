using System.Collections.Concurrent;

namespace MOSMOS.Core.Services;

/// <summary>Tracks per-provider/model rate-limit cooldowns in memory so exhausted models are skipped until their quota recovers.</summary>
public interface IModelCooldownTracker
{
    TimeSpan? GetRemaining(string providerId, string modelId);

    void ReportCooldown(string providerId, string modelId, TimeSpan duration);

    void ClearCooldown(string providerId, string modelId);
}

public sealed class ModelCooldownTracker : IModelCooldownTracker
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _until = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _clock;

    public ModelCooldownTracker(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public TimeSpan? GetRemaining(string providerId, string modelId)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var key = Key(providerId, modelId);
        if (!_until.TryGetValue(key, out var until))
        {
            return null;
        }

        var remaining = until - _clock();
        if (remaining <= TimeSpan.Zero)
        {
            _until.TryRemove(key, out _);
            return null;
        }

        return remaining;
    }

    public void ReportCooldown(string providerId, string modelId, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId) || duration <= TimeSpan.Zero)
        {
            return;
        }

        var until = _clock().Add(duration);
        _until.AddOrUpdate(Key(providerId, modelId), until, (_, existing) => existing > until ? existing : until);
    }

    public void ClearCooldown(string providerId, string modelId)
    {
        if (!string.IsNullOrWhiteSpace(providerId) && !string.IsNullOrWhiteSpace(modelId))
        {
            _until.TryRemove(Key(providerId, modelId), out _);
        }
    }

    private static string Key(string providerId, string modelId) => $"{providerId.Trim()}\n{modelId.Trim()}";
}
