using MOSMOS.Core.Abstractions;
using MOSMOS.Models;

namespace MOSMOS.Tools.Changes;

/// <summary>
/// Central change journal: records every applied, rejected or conflicting file change, persists the original bytes
/// for rollback, verifies changes on disk and rolls single changes back.
/// </summary>
public interface IWorkspaceChangeManager : IChangeVerifier
{
    event EventHandler<FileChangeRecord>? ChangeRecorded;

    /// <summary>Changes for the workspace, newest first.</summary>
    IReadOnlyList<FileChangeRecord> GetChanges(string workspaceRoot);

    Task<IReadOnlyList<FileChangeRecord>> LoadChangesAsync(string workspaceRoot, CancellationToken cancellationToken = default);

    /// <summary>Persists a change record (and its original backup blob) and notifies listeners.</summary>
    Task<FileChangeRecord> RecordAsync(
        string workspaceRoot,
        FileChangeRecord record,
        byte[]? originalBytes,
        CancellationToken cancellationToken = default);

    Task<FileChangeRecord?> FindChangeAsync(string workspaceRoot, string changeId, CancellationToken cancellationToken = default);

    Task<byte[]?> ReadBackupAsync(string workspaceRoot, FileChangeRecord record, CancellationToken cancellationToken = default);

    /// <summary>Rolls back one applied or verified change. Refuses when the file has unsaved editor edits or changed on disk.</summary>
    Task<ChangeRollbackResult> RollbackChangeAsync(string workspaceRoot, string changeId, CancellationToken cancellationToken = default);

    /// <summary>Marks changes as rolled back after a checkpoint restore and notifies listeners.</summary>
    Task<IReadOnlyList<FileChangeRecord>> MarkRolledBackAsync(
        string workspaceRoot,
        IReadOnlyDictionary<string, string?> changeIdToCurrentSha256,
        CancellationToken cancellationToken = default);
}
