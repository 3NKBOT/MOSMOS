using System.Collections.Concurrent;

namespace MOSMOS.Core.Services;

/// <summary>Why a provider/model is temporarily skipped.</summary>
public enum ModelCooldownReason
{
    /// <summary>Rate limit, quota exhaustion, or a permanent model failure.</summary>
    RateLimit,

    /// <summary>The model timed out before producing substantive output and is temporarily excluded.</summary>
    Unresponsive,
}

/// <summary>A cooldown entry with its remaining duration and reason.</summary>
public sealed record ModelCooldown(ModelCooldownReason Reason, TimeSpan Remaining);

/// <summary>Tracks per-provider/model cooldowns in memory so exhausted or unresponsive models are skipped until they recover.</summary>
public interface IModelCooldownTracker
{
    TimeSpan? GetRemaining(string providerId, string modelId);

    ModelCooldown? GetCooldown(string providerId, string modelId);

    void ReportCooldown(
        string providerId,
        string modelId,
        TimeSpan duration,
        ModelCooldownReason reason = ModelCooldownReason.RateLimit);

    void ClearCooldown(string providerId, string modelId);
}

public sealed class ModelCooldownTracker : IModelCooldownTracker
{
    private readonly ConcurrentDictionary<string, Entry> _until = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _clock;

    public ModelCooldownTracker(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public TimeSpan? GetRemaining(string providerId, string modelId) =>
        GetCooldown(providerId, modelId)?.Remaining;

    public ModelCooldown? GetCooldown(string providerId, string modelId)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var key = Key(providerId, modelId);
        if (!_until.TryGetValue(key, out var entry))
        {
            return null;
        }

        var remaining = entry.Until - _clock();
        if (remaining <= TimeSpan.Zero)
        {
            _until.TryRemove(key, out _);
            return null;
        }

        return new ModelCooldown(entry.Reason, remaining);
    }

    public void ReportCooldown(
        string providerId,
        string modelId,
        TimeSpan duration,
        ModelCooldownReason reason = ModelCooldownReason.RateLimit)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId) || duration <= TimeSpan.Zero)
        {
            return;
        }

        var until = _clock().Add(duration);
        _until.AddOrUpdate(
            Key(providerId, modelId),
            new Entry(until, reason),
            (_, existing) => existing.Until > until ? existing : new Entry(until, reason));
    }

    public void ClearCooldown(string providerId, string modelId)
    {
        if (!string.IsNullOrWhiteSpace(providerId) && !string.IsNullOrWhiteSpace(modelId))
        {
            _until.TryRemove(Key(providerId, modelId), out _);
        }
    }

    private static string Key(string providerId, string modelId) => $"{providerId.Trim()}\n{modelId.Trim()}";

    private sealed record Entry(DateTimeOffset Until, ModelCooldownReason Reason);
}
