namespace MOSMOS.Models;

/// <summary>
/// One tracked file-level change. The original content is kept both inline and in a content-addressed backup blob so
/// the change can be inspected, verified and rolled back later (including after a restart).
/// </summary>
public sealed record FileChangeRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string WorkspaceRoot { get; init; } = string.Empty;

    /// <summary>Workspace-relative path using forward slashes.</summary>
    public string RelativePath { get; init; } = string.Empty;

    public FileChangeOperation Operation { get; init; }

    public FileChangeStatus Status { get; init; } = FileChangeStatus.Pending;

    /// <summary>Content before the change. Null when the file did not exist.</summary>
    public string? OriginalContent { get; init; }

    /// <summary>Content after the change. Null for deletion.</summary>
    public string? ModifiedContent { get; init; }

    public string? OriginalSha256 { get; init; }

    /// <summary>Hash of the content written by this change. Null for deletion.</summary>
    public string? ModifiedSha256 { get; init; }

    /// <summary>Hash of the file as last observed on disk (after apply, verification or rollback).</summary>
    public string? CurrentSha256 { get; init; }

    /// <summary>Relative path of the backup blob holding the original bytes, for example <c>blobs/ab12.bak</c>.</summary>
    public string? BackupRef { get; init; }

    public string? CheckpointId { get; init; }

    public string? TaskId { get; init; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? AppliedAt { get; init; }

    public DateTimeOffset? VerifiedAt { get; init; }

    public DateTimeOffset? RolledBackAt { get; init; }

    public string? UnifiedDiff { get; init; }

    public string? Summary { get; init; }

    public string? Error { get; init; }
}
