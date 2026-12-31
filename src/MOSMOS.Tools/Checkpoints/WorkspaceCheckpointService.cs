using System.Text.Json;
using System.Text.Json.Serialization;
using MOSMOS.Core.Abstractions;
using MOSMOS.Models;
using MOSMOS.Tools.Changes;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Tools.Checkpoints;

/// <summary>
/// Pre-modification workspace snapshots with safe, scoped restore. A checkpoint is taken automatically before the
/// first write of an agent task (or an editor save session). Restoring it only touches files that MOSMOS itself
/// changed after the checkpoint; unrelated user files and user edits are never discarded.
/// </summary>
public interface IWorkspaceCheckpointService
{
    event EventHandler<WorkspaceCheckpoint>? CheckpointCreated;

    /// <summary>Checkpoints for the workspace, newest first.</summary>
    IReadOnlyList<WorkspaceCheckpoint> GetCheckpoints(string workspaceRoot);

    Task<IReadOnlyList<WorkspaceCheckpoint>> LoadCheckpointsAsync(string workspaceRoot, CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpoint?> GetCheckpointAsync(string workspaceRoot, string checkpointId, CancellationToken cancellationToken = default);

    /// <summary>Returns the existing checkpoint for <paramref name="taskId"/> or creates one before the first modification.</summary>
    Task<WorkspaceCheckpoint> EnsureCheckpointAsync(string workspaceRoot, string? taskId, CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpoint> CreateCheckpointAsync(
        string workspaceRoot,
        string label,
        string? taskId,
        CancellationToken cancellationToken = default);

    Task<CheckpointRestoreResult> RestoreCheckpointAsync(
        string workspaceRoot,
        string checkpointId,
        CancellationToken cancellationToken = default);
}

public sealed class WorkspaceCheckpointService : IWorkspaceCheckpointService
{
    /// <summary>Largest single file copied into a snapshot; larger files are listed as skipped.</summary>
    public const long MaximumFileBytes = 1_048_576;

    /// <summary>Total snapshot budget across all files in one checkpoint.</summary>
    public const long MaximumTotalBytes = 64L * 1_048_576;

    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    private readonly IApplicationDataPaths _paths;
    private readonly IWorkspaceChangeManager _changes;
    private readonly IGitWorkspaceService _git;
    private readonly ILogger<WorkspaceCheckpointService> _logger;
    private readonly IUnsavedBufferProvider? _unsavedBuffers;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Store> _stores = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WorkspaceCheckpointService(
        IApplicationDataPaths paths,
        IWorkspaceChangeManager changes,
        IGitWorkspaceService git,
        ILogger<WorkspaceCheckpointService> logger,
        IUnsavedBufferProvider? unsavedBuffers = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _changes = changes ?? throw new ArgumentNullException(nameof(changes));
        _git = git ?? throw new ArgumentNullException(nameof(git));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _unsavedBuffers = unsavedBuffers;
    }

    public event EventHandler<WorkspaceCheckpoint>? CheckpointCreated;

    public IReadOnlyList<WorkspaceCheckpoint> GetCheckpoints(string workspaceRoot)
    {
        // Synchronous read API: the critical section contains no awaits, so this cannot deadlock on a sync context.
        _gate.Wait();
        try
        {
            var store = GetStore(workspaceRoot);
            store.EnsureLoaded(_logger);
            return store.Checkpoints.OrderByDescending(checkpoint => checkpoint.CreatedAt).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<WorkspaceCheckpoint>> LoadCheckpointsAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = GetStore(workspaceRoot);
            store.EnsureLoaded(_logger);
            return store.Checkpoints.OrderByDescending(checkpoint => checkpoint.CreatedAt).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WorkspaceCheckpoint?> GetCheckpointAsync(string workspaceRoot, string checkpointId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = GetStore(workspaceRoot);
            store.EnsureLoaded(_logger);
            return store.Checkpoints.FirstOrDefault(checkpoint => string.Equals(checkpoint.Id, checkpointId, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WorkspaceCheckpoint> EnsureCheckpointAsync(string workspaceRoot, string? taskId, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var store = GetStore(workspaceRoot);
                store.EnsureLoaded(_logger);
                var existing = store.Checkpoints
                    .Where(checkpoint => string.Equals(checkpoint.TaskId, taskId, StringComparison.Ordinal))
                    .OrderByDescending(checkpoint => checkpoint.CreatedAt)
                    .FirstOrDefault();
                if (existing is not null)
                {
                    return existing;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        var label = string.IsNullOrWhiteSpace(taskId) ? "Before manual edit" : $"Before edits of task {taskId}";
        return await CreateCheckpointAsync(workspaceRoot, label, taskId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkspaceCheckpoint> CreateCheckpointAsync(
        string workspaceRoot,
        string label,
        string? taskId,
        CancellationToken cancellationToken = default)
    {
        var resolver = new WorkspacePathResolver(workspaceRoot);
        var root = resolver.Root;
        cancellationToken.ThrowIfCancellationRequested();

        // Inspect Git (read-only) before acquiring the store gate: only read-only commands + `stash create` are used.
        GitWorkspaceStatus? gitStatus = null;
        string? gitSnapshot = null;
        try
        {
            gitStatus = await _git.InspectAsync(root, cancellationToken).ConfigureAwait(false);
            if (gitStatus.IsRepository)
            {
                gitSnapshot = await _git.TryCreateSnapshotAsync(root, label, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Git checkpoint inspection failed for {WorkspaceRoot}; falling back to a local backup.", root);
        }

        var kind = gitStatus?.IsRepository == true ? CheckpointKind.Git : CheckpointKind.LocalBackup;
        var id = Guid.NewGuid().ToString("N");
        var snapshotDirectory = WorkspaceDataLayout.GetWorkspaceDirectory(_paths, root);
        var blobsDirectory = Path.Combine(snapshotDirectory, "checkpoints", id, "blobs");
        Directory.CreateDirectory(blobsDirectory);

        var files = new List<CheckpointFileEntry>();
        var skipped = new List<string>();
        var skippedCount = 0;
        long totalBytes = 0;
        var truncated = false;

        var workspaceFiles = new List<string>();
        skippedCount += CollectWorkspaceFiles(root, workspaceFiles, cancellationToken);

        foreach (var filePath in workspaceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = WorkspaceEnumeration.ToRelative(root, filePath);
            try
            {
                var info = new FileInfo(filePath);
                if (info.Length > MaximumFileBytes || totalBytes + info.Length > MaximumTotalBytes)
                {
                    truncated = true;
                    skipped.Add(relative);
                    continue;
                }

                var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
                totalBytes += bytes.Length;
                var hash = FileHashes.Sha256(bytes);
                var blobPath = Path.Combine(blobsDirectory, hash + ".bin");
                if (!File.Exists(blobPath))
                {
                    AtomicFileWriter.WriteAllBytes(blobPath, bytes, overwrite: false);
                }

                files.Add(new CheckpointFileEntry(relative, hash, bytes.Length));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file may be locked by another process; it simply is not part of the snapshot.
                truncated = true;
                skippedCount++;
                skipped.Add(relative);
                _logger.LogDebug(ex, "Skipping {File} while creating checkpoint {CheckpointId}.", relative, id);
            }
        }

        var checkpoint = new WorkspaceCheckpoint
        {
            Id = id,
            WorkspaceRoot = root,
            Label = string.IsNullOrWhiteSpace(label) ? "Checkpoint" : label.Trim(),
            Kind = kind,
            TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId,
            CreatedAt = DateTimeOffset.UtcNow,
            GitHead = gitStatus?.Head,
            GitBranch = gitStatus?.Branch,
            GitSnapshotObject = gitSnapshot,
            Files = files,
            SkippedPaths = skipped,
            Truncated = truncated,
            SkippedFileCount = skippedCount,
            Note = kind == CheckpointKind.Git
                ? "Git-aware checkpoint (read-only inspection; git stash create snapshot object; no commit, branch or ref was changed)."
                : gitStatus?.Error ?? "Local backup checkpoint (Git repository was not available).",
        };

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = GetStore(root);
            store.EnsureLoaded(_logger);
            Directory.CreateDirectory(store.Directory);
            store.Checkpoints.Add(checkpoint);
            await PersistAsync(store, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        _logger.LogInformation(
            "Created {Kind} checkpoint {CheckpointId} for {WorkspaceRoot}: {FileCount} file(s), {Bytes} bytes, truncated={Truncated}.",
            checkpoint.Kind,
            checkpoint.Id,
            root,
            checkpoint.Files.Count,
            totalBytes,
            checkpoint.Truncated);
        CheckpointCreated?.Invoke(this, checkpoint);
        return checkpoint;
    }

    public async Task<CheckpointRestoreResult> RestoreCheckpointAsync(
        string workspaceRoot,
        string checkpointId,
        CancellationToken cancellationToken = default)
    {
        var resolver = new WorkspacePathResolver(workspaceRoot);
        var root = resolver.Root;

        WorkspaceCheckpoint? checkpoint;
        string snapshotRoot;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = GetStore(root);
            store.EnsureLoaded(_logger);
            checkpoint = store.Checkpoints.FirstOrDefault(item => string.Equals(item.Id, checkpointId, StringComparison.OrdinalIgnoreCase));
            snapshotRoot = store.Directory;
        }
        finally
        {
            _gate.Release();
        }

        if (checkpoint is null)
        {
            return new CheckpointRestoreResult { Success = false, Message = $"Checkpoint '{checkpointId}' was not found for this workspace." };
        }

        // Only files MOSMOS itself wrote after the checkpoint was taken are eligible for restore. Any other file is
        // never read, modified or deleted, so unrelated user work stays exactly as it is.
        var changes = await _changes.LoadChangesAsync(root, cancellationToken).ConfigureAwait(false);
        var changedByMOSMOS = changes
            .Where(change => change.AppliedAt is { } appliedAt
                && change.Status is FileChangeStatus.Applied or FileChangeStatus.Verified or FileChangeStatus.Conflict
                && (appliedAt >= checkpoint.CreatedAt
                    || string.Equals(change.CheckpointId, checkpoint.Id, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(change => change.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(change => change.AppliedAt).ThenBy(change => change.CreatedAt).ToList(),
                StringComparer.OrdinalIgnoreCase);

        if (changedByMOSMOS.Count == 0)
        {
            return new CheckpointRestoreResult
            {
                Success = true,
                Message = "The workspace already matches this checkpoint; MOSMOS made no changes after it was taken.",
            };
        }

        var snapshotFiles = checkpoint.Files.ToDictionary(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase);
        // snapshotRoot is already the workspace's "checkpoints" directory; blobs live under <snapshotRoot>/<checkpoint id>/blobs.
        var blobsDirectory = Path.Combine(snapshotRoot, checkpoint.Id, "blobs");

        var restored = new List<string>();
        var deleted = new List<string>();
        var conflicts = new List<string>();
        var errors = new List<string>();
        var pathTargets = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var touchedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (relativePath, pathChanges) in changedByMOSMOS.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.IsPathRooted(relativePath))
            {
                conflicts.Add($"{relativePath}: external files are not part of the workspace checkpoint; undo the individual change instead.");
                continue;
            }

            string fullPath;
            try
            {
                fullPath = resolver.Resolve(relativePath);
            }
            catch (Exception ex) when (ex is WorkspaceAccessException or IOException or UnauthorizedAccessException)
            {
                conflicts.Add($"{relativePath}: {ex.Message}");
                continue;
            }

            if (Directory.Exists(fullPath))
            {
                conflicts.Add($"{relativePath}: the path is now a directory.");
                continue;
            }

            if (_unsavedBuffers?.TryGetUnsavedBuffer(root, fullPath, out _) == true)
            {
                conflicts.Add($"{relativePath}: has unsaved editor changes. Save or revert them before restoring the checkpoint.");
                continue;
            }

            var lastChange = pathChanges[^1];
            var diskExists = File.Exists(fullPath);
            string? diskHash = null;
            if (diskExists)
            {
                try
                {
                    diskHash = FileHashes.Sha256(await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    conflicts.Add($"{relativePath}: could not be read before restore ({ex.Message}).");
                    continue;
                }
            }

            snapshotFiles.TryGetValue(relativePath, out var snapshotEntry);
            var targetExists = snapshotEntry is not null;
            var targetHash = snapshotEntry?.Sha256;

            // The disk must be either in the state MOSMOS left it in, or already in the snapshot state. If the user
            // (or another tool) edited the file after MOSMOS wrote it, restoring would discard that work: conflict.
            var matchesMOSMOSResult = string.Equals(diskHash, lastChange.ModifiedSha256, StringComparison.OrdinalIgnoreCase)
                && diskExists == (lastChange.ModifiedSha256 is not null);
            var matchesTarget = string.Equals(diskHash, targetHash, StringComparison.OrdinalIgnoreCase) && diskExists == targetExists;
            if (!matchesMOSMOSResult && !matchesTarget)
            {
                conflicts.Add($"{relativePath}: changed on disk outside MOSMOS after the agent write; left untouched.");
                continue;
            }

            pathTargets[relativePath] = targetHash;
            if (matchesTarget)
            {
                continue;
            }

            try
            {
                if (targetExists)
                {
                    var blobPath = Path.Combine(blobsDirectory, snapshotEntry!.Sha256 + ".bin");
                    if (!File.Exists(blobPath))
                    {
                        errors.Add($"{relativePath}: the checkpoint backup blob is missing.");
                        pathTargets.Remove(relativePath);
                        continue;
                    }

                    var bytes = await File.ReadAllBytesAsync(blobPath, cancellationToken).ConfigureAwait(false);
                    var parent = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                        touchedDirectories.Add(parent);
                    }

                    // Re-validate after creating directories so a reparse point cannot redirect the write.
                    fullPath = resolver.Resolve(relativePath);
                    AtomicFileWriter.WriteAllBytes(fullPath, bytes, overwrite: true);
                    restored.Add(relativePath);
                }
                else
                {
                    if (diskExists)
                    {
                        File.Delete(fullPath);
                    }

                    deleted.Add(relativePath);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WorkspaceAccessException)
            {
                errors.Add($"{relativePath}: restore failed ({ex.Message}).");
                pathTargets.Remove(relativePath);
            }
        }

        if (pathTargets.Count > 0)
        {
            // Every change to a restored/deleted path is marked rolled back, not only the last one.
            var rolledBack = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (relativePath, targetHash) in pathTargets)
            {
                foreach (var change in changedByMOSMOS[relativePath])
                {
                    rolledBack[change.Id] = targetHash;
                }
            }

            await _changes.MarkRolledBackAsync(root, rolledBack, cancellationToken).ConfigureAwait(false);
        }

        if (conflicts.Count == 0)
        {
            // Remove directories that became empty because files created after the checkpoint were removed again.
            foreach (var directory in touchedDirectories.OrderByDescending(path => path.Length))
            {
                TryRemoveEmptyDirectory(directory, root);
            }
        }

        var success = conflicts.Count == 0 && errors.Count == 0;
        var parts = new List<string>();
        if (restored.Count > 0)
        {
            parts.Add($"restored {restored.Count} file(s)");
        }

        if (deleted.Count > 0)
        {
            parts.Add($"removed {deleted.Count} file(s) created after the checkpoint");
        }

        if (conflicts.Count > 0)
        {
            parts.Add($"{conflicts.Count} conflict(s): {string.Join("; ", conflicts)}");
        }

        if (errors.Count > 0)
        {
            parts.Add($"{errors.Count} error(s): {string.Join("; ", errors)}");
        }

        if (parts.Count == 0)
        {
            parts.Add("no files needed restoring");
        }

        var message = (success ? "Checkpoint restored: " : "Checkpoint restore incomplete: ") + string.Join("; ", parts) + ".";
        _logger.LogInformation("Restore of checkpoint {CheckpointId} finished: {Message}", checkpoint.Id, message);
        return new CheckpointRestoreResult
        {
            Success = success,
            Message = message,
            RestoredFiles = restored,
            DeletedFiles = deleted,
            Conflicts = conflicts,
        };
    }

    private static int CollectWorkspaceFiles(string root, List<string> files, CancellationToken cancellationToken)
    {
        var skipped = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            foreach (var child in WorkspaceEnumeration.EnumerateDirectories(directory, includeIgnored: false, ref skipped))
            {
                pending.Push(child);
            }

            foreach (var file in WorkspaceEnumeration.EnumerateFiles(directory, ref skipped))
            {
                if (Path.GetFileName(file).StartsWith(".mosmos-tmp-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                files.Add(file);
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return skipped;
    }

    private static void TryRemoveEmptyDirectory(string directory, string root)
    {
        try
        {
            var current = directory;
            while (!string.IsNullOrEmpty(current)
                && !string.Equals(Path.TrimEndingDirectorySeparator(current), root, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(current)
                && !Directory.EnumerateFileSystemEntries(current).Any())
            {
                Directory.Delete(current);
                current = Path.GetDirectoryName(current);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup only.
        }
    }

    private async Task PersistAsync(Store store, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(store.Directory);
        var json = JsonSerializer.Serialize(store.Checkpoints, SerializerOptions);
        var temporaryPath = store.IndexFile + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, json, new System.Text.UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        File.Move(temporaryPath, store.IndexFile, overwrite: true);
    }

    private Store GetStore(string workspaceRoot)
    {
        var root = WorkspaceDataLayout.NormalizeRoot(workspaceRoot);
        return _stores.GetOrAdd(root, static (normalizedRoot, paths) =>
        {
            var directory = Path.Combine(WorkspaceDataLayout.GetWorkspaceDirectory(paths, normalizedRoot), "checkpoints");
            return new Store(normalizedRoot, directory);
        }, _paths);
    }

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

    private sealed class Store
    {
        public Store(string root, string directory)
        {
            Root = root;
            Directory = directory;
            IndexFile = Path.Combine(directory, "index.json");
        }

        public string Root { get; }

        public string Directory { get; }

        public string IndexFile { get; }

        public List<WorkspaceCheckpoint> Checkpoints { get; } = [];

        private bool _loaded;

        public void EnsureLoaded(ILogger logger)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            if (!File.Exists(IndexFile))
            {
                return;
            }

            try
            {
                var json = File.ReadAllText(IndexFile);
                var loaded = JsonSerializer.Deserialize<List<WorkspaceCheckpoint>>(json, SerializerOptions);
                if (loaded is not null)
                {
                    Checkpoints.AddRange(loaded.Where(checkpoint => checkpoint is not null));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(ex, "Could not load checkpoint index {IndexFile}; starting with no checkpoints.", IndexFile);
            }
        }
    }
}
