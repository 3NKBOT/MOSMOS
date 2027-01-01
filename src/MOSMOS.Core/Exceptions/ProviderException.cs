namespace MOSMOS.Core.Exceptions;

/// <summary>A model provider could not be resolved, reached, or understood.</summary>
public sealed class ProviderException : MOSMOSException
{
    public ProviderException(
        string message,
        int? statusCode = null,
        Exception? innerException = null,
        bool isTransient = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        IsTransient = isTransient;
    }

    /// <summary>HTTP status code when the failure came from a non-success response.</summary>
    public int? StatusCode { get; }

    /// <summary>True when the same request may succeed after a short wait (network interruption, timeout, rate limit, or server error).</summary>
    public bool IsTransient { get; }

    /// <summary>
    /// True when the provider timed out (request deadline, idle stream deadline, or first-response deadline)
    /// rather than returning an explicit protocol error.
    /// </summary>
    public bool IsTimeout { get; init; }

    /// <summary>Server-requested wait before retrying (from RetryInfo, Retry-After, or the quota message), when reported.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>True when the failure is a daily (per-day) quota exhaustion rather than a short per-minute window.</summary>
    public bool IsDailyQuota { get; init; }

    /// <summary>True when the quota limit itself is zero (for example a model with no free-tier quota), so waiting never helps.</summary>
    public bool IsZeroQuota { get; init; }

    public static bool IsRetryableStatus(int? statusCode) => statusCode is 408 or 409 or 425 or 429 or >= 500 and <= 599;
}
