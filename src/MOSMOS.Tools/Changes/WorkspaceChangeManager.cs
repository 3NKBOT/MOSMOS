using System.Text.Json;
using System.Text.Json.Serialization;
using MOSMOS.Core.Abstractions;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Tools.Changes;

/// <summary>
/// File-backed change manager. State lives under the per-user application data folder (never inside the workspace):
/// <c>workspaces/&lt;hash&gt;/changes.json</c> plus content-addressed backup blobs under <c>blobs/</c>.
/// </summary>
public sealed class WorkspaceChangeManager : IWorkspaceChangeManager
{
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    private readonly IApplicationDataPaths _paths;
    private readonly ILogger<WorkspaceChangeManager> _logger;
    private readonly IUnsavedBufferProvider? _unsavedBuffers;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WorkspaceStore> _stores = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WorkspaceChangeManager(
        IApplicationDataPaths paths,
        ILogger<WorkspaceChangeManager> logger,
        IUnsavedBufferProvider? unsavedBuffers = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _unsavedBuffers = unsavedBuffers;
    }

    public event EventHandler<FileChangeRecord>? ChangeRecorded;

    public IReadOnlyList<FileChangeRecord> GetChanges(string workspaceRoot)
    {
        var store = GetStore(workspaceRoot);
        // Synchronous read API: the critical section contains no awaits, so this cannot deadlock on a sync context.
        _gate.Wait();
        try
        {
            store.EnsureLoaded(_logger);
            return store.Changes.OrderByDescending(change => change.CreatedAt).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<FileChangeRecord>> LoadChangesAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = GetStore(workspaceRoot);
            store.EnsureLoaded(_logger);
            return store.Changes.OrderByDescending(change => change.CreatedAt).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<FileChangeRecord> RecordAsync(
        string workspaceRoot,
        FileChangeRecord record,
        byte[]? originalBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        FileChangeRecord saved;
        WorkspaceStore store;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            store = GetStore(workspaceRoot);
            store.EnsureLoaded(_logger);
            Directory.CreateDirectory(store.Directory);

            saved = record with
            {
                WorkspaceRoot = store.Root,
                RelativePath = NormalizeRelativePath(record.RelativePath),
                Id = string.IsNullOrWhiteSpace(record.Id) ? Guid.NewGuid().ToString("N") : record.Id,
                CreatedAt = record.CreatedAt == default ? DateTimeOffset.UtcNow : record.CreatedAt,
            };

            if (originalBytes is not null && !string.IsNullOrEmpty(saved.OriginalSha256))
            {
                var blobsDirectory = Path.Combine(store.Directory, "blobs");
                Directory.CreateDirectory(blobsDirectory);
                var blobName = saved.OriginalSha256 + ".bak";
                var blobPath = Path.Combine(blobsDirectory, blobName);
                if (!File.Exists(blobPath))
                {
                    AtomicFileWriter.WriteAllBytes(blobPath, originalBytes, overwrite: false);
                }

                saved = saved with { BackupRef = "blobs/" + blobName };
            }

            store.Changes.Add(saved);
            await PersistAsync(store, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        ChangeRecorded?.Invoke(this, saved);
        return saved;
    }

    public async Task<FileChangeRecord?> FindChangeAsync(string workspaceRoot, string changeId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = GetStore(workspaceRoot);
            store.EnsureLoaded(_logger);
            return store.Changes.FirstOrDefault(change => string.Equals(change.Id, changeId, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<byte[]?> ReadBackupAsync(string workspaceRoot, FileChangeRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var store = GetStore(workspaceRoot);
        if (string.IsNullOrWhiteSpace(record.BackupRef))
        {
            return Task.FromResult<byte[]?>(null);
        }

        var backupPath = Path.GetFullPath(Path.Combine(store.Directory, record.BackupRef.Replace('/', Path.DirectorySeparatorChar)));
        var storePrefix = Path.TrimEndingDirectorySeparator(store.Directory) + Path.DirectorySeparatorChar;
        if (!backupPath.StartsWith(storePrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(backupPath))
        {
            return Task.FromResult<byte[]?>(null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<byte[]?>(File.ReadAllBytes(backupPath));
    }

    public async Task<ChangeVerificationResult> VerifyTaskChangesAsync(
        string workspaceRoot,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        WorkspaceStore store;
        var verifiedFiles = new List<string>();
        var failures = new List<string>();
        var notified = new List<FileChangeRecord>();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            store = GetStore(workspaceRoot);
            store.EnsureLoaded(_logger);

            var candidates = store.Changes
                .Where(change => change.Status == FileChangeStatus.Applied
                    && string.Equals(change.TaskId, taskId, StringComparison.Ordinal))
                .ToList();

            if (candidates.Count == 0)
            {
                return ChangeVerificationResult.NoChanges;
            }

            var updated = store.Changes.ToList();
            void ApplyUpdate(FileChangeRecord original, FileChangeRecord replacement)
            {
                var replaced = Replace(original, replacement);
                var idx = updated.FindIndex(item => string.Equals(item.Id, original.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    updated[idx] = replaced;
                }
                notified.Add(replaced);
            }

            var latestByPath = new Dictionary<string, FileChangeRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in store.Changes)
            {
                if (item.Status != FileChangeStatus.RolledBack)
                {
                    latestByPath[item.RelativePath] = item;
                }
            }

            var pathVerified = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            foreach (var change in candidates)
            {
                if (latestByPath.TryGetValue(change.RelativePath, out var latest)
                    && !string.Equals(change.Id, latest.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                var observation = ObserveAsync(workspaceRoot, change.RelativePath, cancellationToken).ConfigureAwait(false);
                var (exists, currentHash, error) = await observation;

                if (change.Operation == FileChangeOperation.Delete)
                {
                    if (error is not null)
                    {
                        pathVerified[change.RelativePath] = false;
                        failures.Add($"{change.RelativePath}: {error}");
                        ApplyUpdate(change, change with
                        {
                            Status = FileChangeStatus.Conflict,
                            Error = error,
                            CurrentSha256 = currentHash,
                        });
                    }
                    else if (exists)
                    {
                        pathVerified[change.RelativePath] = false;
                        var message = $"{change.RelativePath}: the file exists again on disk after it was deleted.";
                        failures.Add(message);
                        ApplyUpdate(change, change with
                        {
                            Status = FileChangeStatus.Conflict,
                            Error = message,
                            CurrentSha256 = currentHash,
                        });
                    }
                    else
                    {
                        pathVerified[change.RelativePath] = true;
                        verifiedFiles.Add(change.RelativePath);
                        ApplyUpdate(change, change with
                        {
                            Status = FileChangeStatus.Verified,
                            VerifiedAt = DateTimeOffset.UtcNow,
                            CurrentSha256 = null,
                            Error = null,
                        });
                    }

                    continue;
                }

                if (error is not null)
                {
                    pathVerified[change.RelativePath] = false;
                    failures.Add($"{change.RelativePath}: {error}");
                    ApplyUpdate(change, change with
                    {
                        Status = FileChangeStatus.Conflict,
                        Error = error,
                        CurrentSha256 = currentHash,
                    });
                }
                else if (!exists)
                {
                    pathVerified[change.RelativePath] = false;
                    var message = $"{change.RelativePath}: the file no longer exists on disk.";
                    failures.Add(message);
                    ApplyUpdate(change, change with
                    {
                        Status = FileChangeStatus.Conflict,
                        Error = message,
                        CurrentSha256 = null,
                    });
                }
                else if (string.Equals(currentHash, change.ModifiedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    pathVerified[change.RelativePath] = true;
                    verifiedFiles.Add(change.RelativePath);
                    ApplyUpdate(change, change with
                    {
                        Status = FileChangeStatus.Verified,
                        VerifiedAt = DateTimeOffset.UtcNow,
                        CurrentSha256 = currentHash,
                        Error = null,
                    });
                }
                else
                {
                    pathVerified[change.RelativePath] = false;
                    var message = $"{change.RelativePath}: the file on disk changed after MOSMOS wrote it (expected sha256 {Short(change.ModifiedSha256)}, found {Short(currentHash)}).";
                    failures.Add(message);
                    ApplyUpdate(change, change with
                    {
                        Status = FileChangeStatus.Conflict,
                        Error = message,
                        CurrentSha256 = currentHash,
                    });
                }
            }

            foreach (var change in candidates)
            {
                if (latestByPath.TryGetValue(change.RelativePath, out var latest)
                    && !string.Equals(change.Id, latest.Id, StringComparison.OrdinalIgnoreCase)
                    && pathVerified.TryGetValue(change.RelativePath, out var verified)
                    && verified)
                {
                    ApplyUpdate(change, change with
                    {
                        Status = FileChangeStatus.Verified,
                        VerifiedAt = DateTimeOffset.UtcNow,
                        CurrentSha256 = null,
                        Error = null,
                    });
                }
            }

            store.Changes.Clear();
            store.Changes.AddRange(updated);
            await PersistAsync(store, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        foreach (var change in notified)
        {
            ChangeRecorded?.Invoke(this, change);
        }

        if (failures.Count > 0)
        {
            return new ChangeVerificationResult
            {
                Outcome = ChangeVerificationOutcome.Failed,
                VerifiedFiles = verifiedFiles,
                Failures = failures,
                Summary = $"Verification failed for {failures.Count} change(s): {string.Join("; ", failures)}",
            };
        }

        return new ChangeVerificationResult
        {
            Outcome = ChangeVerificationOutcome.Verified,
            VerifiedFiles = verifiedFiles,
            Failures = [],
            Summary = $"Verified {verifiedFiles.Count} file change(s) against the disk: {string.Join(", ", verifiedFiles)}.",
        };
    }

    public async Task<ChangeRollbackResult> RollbackChangeAsync(
        string workspaceRoot,
        string changeId,
        CancellationToken cancellationToken = default)
    {
        WorkspaceStore store;
        FileChangeRecord? updated = null;
        string message;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            store = GetStore(workspaceRoot);
            store.EnsureLoaded(_logger);
            var change = store.Changes.FirstOrDefault(item => string.Equals(item.Id, changeId, StringComparison.OrdinalIgnoreCase));
            if (change is null)
            {
                return Failure($"Change '{changeId}' was not found in the change journal.");
            }

            if (change.Status is not (FileChangeStatus.Applied or FileChangeStatus.Verified))
            {
                return Failure($"The change is {change.Status} and cannot be rolled back.");
            }

            string fullPath;
            var allowOutside = Path.IsPathRooted(change.RelativePath);
            try
            {
                fullPath = new WorkspacePathResolver(workspaceRoot, allowOutside).Resolve(change.RelativePath);
            }
            catch (Exception ex) when (ex is WorkspaceAccessException or IOException or UnauthorizedAccessException)
            {
                updated = change with { Status = FileChangeStatus.Conflict, Error = ex.Message };
                return await PersistConflictAsync(store, change, updated, ex.Message, cancellationToken).ConfigureAwait(false);
            }

            if (_unsavedBuffers?.TryGetUnsavedBuffer(workspaceRoot, fullPath, out _) == true)
            {
                return Failure($"'{change.RelativePath}' has unsaved editor changes. Save or revert them before rolling back.");
            }

            var exists = File.Exists(fullPath);
            string? diskHash = null;
            if (exists)
            {
                try
                {
                    diskHash = FileHashes.Sha256(await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Failure($"Could not read '{change.RelativePath}' before rollback: {ex.Message}");
                }
            }

            if (change.Operation == FileChangeOperation.Create)
            {
                if (!exists)
                {
                    updated = change with
                    {
                        Status = FileChangeStatus.Conflict,
                        Error = "The created file no longer exists on disk.",
                    };
                    return await PersistConflictAsync(store, change, updated, updated.Error!, cancellationToken).ConfigureAwait(false);
                }

                if (!string.Equals(diskHash, change.ModifiedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    updated = change with
                    {
                        Status = FileChangeStatus.Conflict,
                        CurrentSha256 = diskHash,
                        Error = "The file changed on disk after MOSMOS created it; rollback would discard external edits.",
                    };
                    return await PersistConflictAsync(store, change, updated, updated.Error!, cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    File.Delete(fullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Failure($"Could not delete '{change.RelativePath}' during rollback: {ex.Message}");
                }

                updated = change with
                {
                    Status = FileChangeStatus.RolledBack,
                    RolledBackAt = DateTimeOffset.UtcNow,
                    CurrentSha256 = null,
                    Error = null,
                };
                message = $"Rolled back: deleted '{change.RelativePath}'. The file did not exist before this change.";
            }
            else
            {
                if (change.Operation == FileChangeOperation.Delete)
                {
                    if (exists)
                    {
                        updated = change with
                        {
                            Status = FileChangeStatus.Conflict,
                            CurrentSha256 = diskHash,
                            Error = "A file exists at the deleted path; rollback would overwrite external content.",
                        };
                        return await PersistConflictAsync(store, change, updated, updated.Error!, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    if (!exists)
                    {
                        updated = change with
                        {
                            Status = FileChangeStatus.Conflict,
                            CurrentSha256 = null,
                            Error = "The modified file no longer exists on disk; rollback cannot restore it safely.",
                        };
                        return await PersistConflictAsync(store, change, updated, updated.Error!, cancellationToken).ConfigureAwait(false);
                    }

                    if (!string.Equals(diskHash, change.ModifiedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        updated = change with
                        {
                            Status = FileChangeStatus.Conflict,
                            CurrentSha256 = diskHash,
                            Error = "The file changed on disk after MOSMOS modified it; rollback would discard external edits.",
                        };
                        return await PersistConflictAsync(store, change, updated, updated.Error!, cancellationToken).ConfigureAwait(false);
                    }
                }

                var backup = await ReadBackupLockedAsync(store, change).ConfigureAwait(false);
                if (backup is null || string.IsNullOrEmpty(change.OriginalSha256))
                {
                    return Failure($"The original content backup for '{change.RelativePath}' is missing; rollback is not possible.");
                }

                try
                {
                    var parent = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    // Re-validate after creating directories so a reparse point cannot be used as a write target.
                    fullPath = new WorkspacePathResolver(workspaceRoot, allowOutside).Resolve(change.RelativePath);
                    AtomicFileWriter.WriteAllBytes(fullPath, backup, overwrite: change.Operation != FileChangeOperation.Delete);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WorkspaceAccessException)
                {
                    return Failure($"Could not restore '{change.RelativePath}': {ex.Message}");
                }

                updated = change with
                {
                    Status = FileChangeStatus.RolledBack,
                    RolledBackAt = DateTimeOffset.UtcNow,
                    CurrentSha256 = change.OriginalSha256,
                    Error = null,
                };
                message = $"Rolled back: restored '{change.RelativePath}' to its original content.";
            }

            Replace(store, updated);
            await PersistAsync(store, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        ChangeRecorded?.Invoke(this, updated!);
        _logger.LogInformation("Rolled back change {ChangeId} ({Operation} {Path}): {Message}", updated!.Id, updated.Operation, updated.RelativePath, message);
        return new ChangeRollbackResult { Success = true, Message = message, Change = updated };

        ChangeRollbackResult Failure(string text) => new() { Success = false, Message = text };
    }

    public async Task<IReadOnlyList<FileChangeRecord>> MarkRolledBackAsync(
        string workspaceRoot,
        IReadOnlyDictionary<string, string?> changeIdToCurrentSha256,
        CancellationToken cancellationToken = default)
    {
        var updated = new List<FileChangeRecord>();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = GetStore(workspaceRoot);
            store.EnsureLoaded(_logger);
            if (changeIdToCurrentSha256.Count == 0)
            {
                return updated;
            }

            for (var index = 0; index < store.Changes.Count; index++)
            {
                var change = store.Changes[index];
                if (!changeIdToCurrentSha256.TryGetValue(change.Id, out var restoredSha))
                {
                    continue;
                }

                var replaced = change with
                {
                    Status = FileChangeStatus.RolledBack,
                    RolledBackAt = DateTimeOffset.UtcNow,
                    CurrentSha256 = restoredSha,
                    Error = null,
                };
                store.Changes[index] = replaced;
                updated.Add(replaced);
            }

            await PersistAsync(store, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        foreach (var change in updated)
        {
            ChangeRecorded?.Invoke(this, change);
        }

        return updated;
    }

    private async Task<ChangeRollbackResult> PersistConflictAsync(
        WorkspaceStore store,
        FileChangeRecord original,
        FileChangeRecord conflict,
        string message,
        CancellationToken cancellationToken)
    {
        Replace(store, conflict);
        await PersistAsync(store, cancellationToken).ConfigureAwait(false);
        ChangeRecorded?.Invoke(this, conflict);
        _logger.LogWarning("Rollback conflict for change {ChangeId} ({Path}): {Message}", original.Id, original.RelativePath, message);
        return new ChangeRollbackResult { Success = false, Message = message, Change = conflict };
    }

    private static async Task<(bool Exists, string? Hash, string? Error)> ObserveAsync(
        string workspaceRoot,
        string relativePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var resolver = new WorkspacePathResolver(workspaceRoot, Path.IsPathRooted(relativePath));
            var fullPath = resolver.Resolve(relativePath);
            if (!File.Exists(fullPath))
            {
                return (false, null, null);
            }

            var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            return (true, FileHashes.Sha256(bytes), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WorkspaceAccessException)
        {
            return (false, null, ex.Message);
        }
    }

    private async Task<byte[]?> ReadBackupLockedAsync(WorkspaceStore store, FileChangeRecord change)
    {
        if (string.IsNullOrWhiteSpace(change.BackupRef))
        {
            return null;
        }

        var backupPath = Path.GetFullPath(Path.Combine(store.Directory, change.BackupRef.Replace('/', Path.DirectorySeparatorChar)));
        var storePrefix = Path.TrimEndingDirectorySeparator(store.Directory) + Path.DirectorySeparatorChar;
        if (!backupPath.StartsWith(storePrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(backupPath))
        {
            return null;
        }

        return await File.ReadAllBytesAsync(backupPath).ConfigureAwait(false);
    }

    private async Task PersistAsync(WorkspaceStore store, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(store.Directory);
        var json = JsonSerializer.Serialize(store.Changes, SerializerOptions);
        var temporaryPath = store.ChangesFile + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, json, new System.Text.UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        File.Move(temporaryPath, store.ChangesFile, overwrite: true);
    }

    private WorkspaceStore GetStore(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ArgumentException("A workspace root is required.", nameof(workspaceRoot));
        }

        var root = WorkspaceDataLayout.NormalizeRoot(workspaceRoot);
        return _stores.GetOrAdd(root, static (normalizedRoot, paths) =>
        {
            var directory = Path.Combine(WorkspaceDataLayout.GetWorkspaceDirectory(paths, normalizedRoot), "changes");
            return new WorkspaceStore(normalizedRoot, directory);
        }, _paths);
    }

    private static void Replace(WorkspaceStore store, FileChangeRecord updated)
    {
        for (var index = 0; index < store.Changes.Count; index++)
        {
            if (string.Equals(store.Changes[index].Id, updated.Id, StringComparison.OrdinalIgnoreCase))
            {
                store.Changes[index] = updated;
                return;
            }
        }

        store.Changes.Add(updated);
    }

    private static FileChangeRecord Replace(FileChangeRecord old, FileChangeRecord updated)
    {
        // Observability helper: keep the record list replaceable while returning the new value.
        _ = old;
        return updated;
    }

    private static string NormalizeRelativePath(string path)
    {
        // Rooted paths are absolute paths of external files edited with full file access; keep them rooted so
        // rollback and verification can resolve them again. Workspace-relative paths stay relative.
        var rooted = Path.IsPathRooted(path);
        var normalized = path.Replace('\\', '/');
        return rooted ? normalized : normalized.TrimStart('/');
    }

    private static string Short(string? hash) => string.IsNullOrEmpty(hash) ? "(none)" : hash.Length <= 12 ? hash : hash[..12];

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private sealed class WorkspaceStore
    {
        public WorkspaceStore(string root, string directory)
        {
            Root = root;
            Directory = directory;
            ChangesFile = Path.Combine(directory, "changes.json");
        }

        public string Root { get; }

        public string Directory { get; }

        public string ChangesFile { get; }

        public List<FileChangeRecord> Changes { get; } = [];

        private bool _loaded;

        public void EnsureLoaded(ILogger logger)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            if (!File.Exists(ChangesFile))
            {
                return;
            }

            try
            {
                var json = File.ReadAllText(ChangesFile);
                var loaded = JsonSerializer.Deserialize<List<FileChangeRecord>>(json, SerializerOptions);
                if (loaded is not null)
                {
                    Changes.AddRange(loaded);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(ex, "Could not load change journal {ChangesFile}; starting with an empty journal.", ChangesFile);
            }
        }
    }
}
