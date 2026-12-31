namespace MOSMOS.Models;

public sealed record GitChangedFile(string Status, string Path);

/// <summary>Read-only inspection of a workspace's Git state. MOSMOS never commits, pushes, or resets.</summary>
public sealed record GitWorkspaceStatus
{
    public bool IsGitAvailable { get; init; }

    public bool IsRepository { get; init; }

    public string? Branch { get; init; }

    public string? Head { get; init; }

    public IReadOnlyList<GitChangedFile> ChangedFiles { get; init; } = [];

    public string? Error { get; init; }
}
