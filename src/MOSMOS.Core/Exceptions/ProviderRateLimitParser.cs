using System.Globalization;
using System.Text.RegularExpressions;

namespace MOSMOS.Core.Exceptions;

/// <summary>Extracts retry delays and quota scope from provider error bodies (Gemini RetryInfo/QuotaFailure, Groq/OpenAI messages).</summary>
public static partial class ProviderRateLimitParser
{
    public static ProviderException Enrich(ProviderException exception, string? body = null, TimeSpan? headerRetryAfter = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var text = body is null ? exception.Message : exception.Message + "\n" + body;
        var zeroQuota = IsZeroQuotaRegex().IsMatch(text);
        var dailyQuota = text.Contains("per day limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("PerDay", StringComparison.OrdinalIgnoreCase);
        var retryAfter = Positive(headerRetryAfter)
            ?? FindJsonRetryDelay(text)
            ?? FindTextRetryDelay(text);

        return new ProviderException(exception.Message, exception.StatusCode, exception.InnerException, exception.IsTransient)
        {
            IsTimeout = exception.IsTimeout,
            RetryAfter = retryAfter,
            IsDailyQuota = dailyQuota,
            IsZeroQuota = zeroQuota,
        };
    }

    public static TimeSpan? ParseDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = DurationRegex().Match(value.Trim());
        if (!match.Success)
        {
            return null;
        }

        var totalSeconds = 0d;
        var found = false;
        if (GroupSeconds(match, "h") is { } hours)
        {
            totalSeconds += hours * 3600;
            found = true;
        }

        if (GroupSeconds(match, "m") is { } minutes)
        {
            totalSeconds += minutes * 60;
            found = true;
        }

        if (GroupSeconds(match, "s") is { } seconds)
        {
            totalSeconds += seconds;
            found = true;
        }

        if (!found || totalSeconds <= 0 || totalSeconds > TimeSpan.FromDays(2).TotalSeconds)
        {
            return null;
        }

        return TimeSpan.FromSeconds(totalSeconds);
    }

    private static double? GroupSeconds(Match match, string groupName) =>
        match.Groups[groupName].Success
        && double.TryParse(match.Groups[groupName].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static TimeSpan? Positive(TimeSpan? value) => value is { TotalSeconds: >= 0 } ? value : null;

    private static TimeSpan? FindJsonRetryDelay(string text)
    {
        var match = RetryDelayJsonRegex().Match(text);
        return match.Success ? ParseDuration(match.Groups[1].Value) : null;
    }

    private static TimeSpan? FindTextRetryDelay(string text)
    {
        var match = RetryInTextRegex().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var totalSeconds = 0d;
        var found = false;
        if (GroupSeconds(match, "h") is { } hours)
        {
            totalSeconds += hours * 3600;
            found = true;
        }

        if (GroupSeconds(match, "m") is { } minutes)
        {
            totalSeconds += minutes * 60;
            found = true;
        }

        if (GroupSeconds(match, "s") is { } seconds)
        {
            totalSeconds += seconds;
            found = true;
        }

        if (!found || totalSeconds <= 0 || totalSeconds > TimeSpan.FromDays(2).TotalSeconds)
        {
            return null;
        }

        return TimeSpan.FromSeconds(totalSeconds);
    }

    [GeneratedRegex(@"limit:\s*0\b", RegexOptions.IgnoreCase)]
    private static partial Regex IsZeroQuotaRegex();

    [GeneratedRegex(@"""retryDelay""\s*:\s*""([^""]+)""")]
    private static partial Regex RetryDelayJsonRegex();

    [GeneratedRegex(@"Please retry in\s+(?:(?<h>[0-9]+(?:\.[0-9]+)?)h)?\s*(?:(?<m>[0-9]+(?:\.[0-9]+)?)m)?\s*(?:(?<s>[0-9]+(?:\.[0-9]+)?)s)?")]
    private static partial Regex RetryInTextRegex();

    [GeneratedRegex(@"^(?:(?<h>[0-9]+(?:\.[0-9]+)?)h)?\s*(?:(?<m>[0-9]+(?:\.[0-9]+)?)m)?\s*(?:(?<s>[0-9]+(?:\.[0-9]+)?)s)?$")]
    private static partial Regex DurationRegex();
}
