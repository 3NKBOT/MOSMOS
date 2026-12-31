namespace MOSMOS.Models;

public enum ChangeVerificationOutcome
{
    /// <summary>The task produced no applied changes that need verification.</summary>
    NoChanges,

    /// <summary>Every applied change of the task was re-read from disk and matched the recorded hash.</summary>
    Verified,

    /// <summary>At least one change no longer matches the disk (conflict) or its file is missing.</summary>
    Failed,
}

/// <summary>Result of the mandatory post-edit verification step performed before an agent task may complete.</summary>
public sealed record ChangeVerificationResult
{
    public required ChangeVerificationOutcome Outcome { get; init; }

    public IReadOnlyList<string> VerifiedFiles { get; init; } = [];

    public IReadOnlyList<string> Failures { get; init; } = [];

    public string Summary { get; init; } = string.Empty;

    public static ChangeVerificationResult NoChanges { get; } = new()
    {
        Outcome = ChangeVerificationOutcome.NoChanges,
        Summary = "No file changes were made by this task.",
    };
}
