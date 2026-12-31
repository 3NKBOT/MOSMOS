namespace MOSMOS.Models;

public enum CheckpointKind
{
    /// <summary>A Git-aware checkpoint: workspace snapshot plus Git branch/HEAD and an object snapshot when available.</summary>
    Git,

    /// <summary>Local backup checkpoint used when the workspace is not a Git repository or Git is unavailable.</summary>
    LocalBackup,
}

public sealed record CheckpointFileEntry(string RelativePath, string Sha256, long SizeBytes);

/// <summary>
/// A pre-modification snapshot of the workspace. Restoring a checkpoint only touches files that MOSMOS changed
/// after the checkpoint was taken, so unrelated user modifications are never discarded.
/// </summary>
public sealed record WorkspaceCheckpoint
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string WorkspaceRoot { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public CheckpointKind Kind { get; init; } = CheckpointKind.LocalBackup;

    public string? TaskId { get; init; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    public string? GitHead { get; init; }

    public string? GitBranch { get; init; }

    /// <summary>Git object id produced by <c>git stash create</c> (a dangling snapshot object; no commit, branch or ref is changed).</summary>
    public string? GitSnapshotObject { get; init; }

    public IReadOnlyList<CheckpointFileEntry> Files { get; init; } = [];

    /// <summary>Workspace-relative paths that existed at checkpoint time but were not backed up (size limits).</summary>
    public IReadOnlyList<string> SkippedPaths { get; init; } = [];

    /// <summary>True when some files were not snapshotted because of the per-file or total size limits.</summary>
    public bool Truncated { get; init; }

    public int SkippedFileCount { get; init; }

    public string? Note { get; init; }
}

/// <summary>Outcome of restoring a checkpoint.</summary>
public sealed record CheckpointRestoreResult
{
    public required bool Success { get; init; }

    public required string Message { get; init; }

    public IReadOnlyList<string> RestoredFiles { get; init; } = [];

    public IReadOnlyList<string> DeletedFiles { get; init; } = [];

    /// <summary>Files skipped because they were modified outside MOSMOS after the agent's change.</summary>
    public IReadOnlyList<string> Conflicts { get; init; } = [];
}

/// <summary>Outcome of rolling back a single tracked change.</summary>
public sealed record ChangeRollbackResult
{
    public required bool Success { get; init; }

    public required string Message { get; init; }

    public FileChangeRecord? Change { get; init; }
}
