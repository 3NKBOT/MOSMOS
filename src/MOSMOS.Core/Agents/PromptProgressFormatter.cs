using System.Globalization;
using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

/// <summary>
/// Turns a prompt-processing snapshot into the short live status shown in the chat loader, for example
/// "Processing prompt 81% · 10s left". The math mirrors llama.cpp's own web UI: overall progress is
/// <c>processed / total</c>, while timed progress subtracts the cached prefix, and the ETA extrapolates the elapsed
/// prompt-evaluation time by the remaining share. Estimated progress (from servers that do not report progress) never
/// reaches 100% and marks its ETA with "~"; once the estimate runs out of time it drops the ETA instead of claiming
/// "0s left".
/// </summary>
public static class PromptProgressFormatter
{
    /// <summary>The caption shown before the progress detail in the chat loader.</summary>
    public const string Label = "Processing prompt";

    private const double PercentCompleteCapForEstimates = 0.99;

    /// <summary>Progress percentage (0-100) after removing the cached prefix; estimates are capped at 99%.</summary>
    public static int Percent(PromptProgressInfo progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var fraction = EffectiveFraction(progress);
        return (int)Math.Floor(fraction * 100.0);
    }

    /// <summary>
    /// Remaining prompt-processing time, or null when there is not enough data yet (no tokens evaluated or less than
    /// half a second elapsed). A value of zero means the prompt evaluation looks finished. Estimates drop the ETA
    /// once the modeled remaining time is spent rather than reporting "0s left".
    /// </summary>
    public static TimeSpan? EstimateRemaining(PromptProgressInfo progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var total = progress.RequiredTokens;
        var done = progress.CompletedTokens;
        if (total <= 0 || done <= 0 || progress.Elapsed.TotalSeconds < 0.5)
        {
            return null;
        }

        var remainingSeconds = progress.Elapsed.TotalSeconds * ((double)total / done - 1.0);
        if (progress.IsEstimated && remainingSeconds <= 0.5)
        {
            return null;
        }

        return TimeSpan.FromSeconds(Math.Max(0.0, remainingSeconds));
    }

    /// <summary>Formats just the progress detail, for example "81% · 10s left".</summary>
    public static string FormatDetail(PromptProgressInfo progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var percent = Percent(progress);
        var text = string.Create(CultureInfo.InvariantCulture, $"{percent}%");
        if (EstimateRemaining(progress) is not { } remaining)
        {
            return text;
        }

        var seconds = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
        var approximate = progress.IsEstimated ? "~" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{text} · {approximate}{seconds}s left");
    }

    /// <summary>Formats the complete status line, for example "Processing prompt 81% · 10s left".</summary>
    public static string Format(PromptProgressInfo progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return Label + " " + FormatDetail(progress);
    }

    private static double EffectiveFraction(PromptProgressInfo progress)
    {
        var total = progress.RequiredTokens;
        if (total <= 0)
        {
            return 0.0;
        }

        return Math.Clamp((double)EffectiveCompletedTokens(progress) / total, 0.0, 1.0);
    }

    private static int EffectiveCompletedTokens(PromptProgressInfo progress)
    {
        var done = progress.CompletedTokens;
        if (progress.IsEstimated && progress.RequiredTokens > 0)
        {
            // Floor(0.99 * total) is always below total for total >= 1, so an estimate never reads 100%.
            done = Math.Min(done, (int)Math.Floor(progress.RequiredTokens * PercentCompleteCapForEstimates));
        }

        return done;
    }
}
