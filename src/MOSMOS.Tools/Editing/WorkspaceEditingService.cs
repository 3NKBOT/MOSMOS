using System.Text;
using MOSMOS.Core.Abstractions;
using MOSMOS.Models;
using MOSMOS.Tools.Changes;
using MOSMOS.Tools.Checkpoints;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Tools.Editing;

/// <summary>Outcome of a file-editing operation (agent tool or editor save). Expected failures are typed, never thrown.</summary>
public sealed record FileEditResult
{
    public required bool Success { get; init; }

    /// <summary>Stable machine-readable failure code, for example <c>conflict</c>, <c>read_required</c> or <c>approval_denied</c>.</summary>
    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public FileChangeRecord? Change { get; init; }

    public string? RelativePath { get; init; }

    public string? UnifiedDiff { get; init; }

    public int LinesAdded { get; init; }

    public int LinesRemoved { get; init; }

    public int? LineCount { get; init; }

    /// <summary>New file content hash, or null for a deletion.</summary>
    public string? Sha256 { get; init; }

    public string? Note { get; init; }

    public static FileEditResult Fail(string code, string message) => new()
    {
        Success = false,
        ErrorCode = code,
        ErrorMessage = message,
    };
}

/// <summary>Result of loading a file into the embedded editor.</summary>
public sealed record EditorFileLoadResult
{
    public required bool Success { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public string RelativePath { get; init; } = string.Empty;

    public string FullPath { get; init; } = string.Empty;

    public bool Exists { get; init; }

    public string Content { get; init; } = string.Empty;

    /// <summary>SHA-256 of the bytes on disk, or null when the file does not exist yet.</summary>
    public string? Sha256 { get; init; }

    public string EncodingName { get; init; } = "UTF-8";

    public bool HasBom { get; init; }

    public long SizeBytes { get; init; }

    /// <summary>True when the file was explicitly attached from outside the active workspace (read-only snapshot).</summary>
    public bool IsExternal { get; init; }

    public static EditorFileLoadResult Fail(string code, string message, string relativePath = "", string fullPath = "") => new()
    {
        Success = false,
        ErrorCode = code,
        ErrorMessage = message,
        RelativePath = relativePath,
        FullPath = fullPath,
    };
}

/// <summary>
/// The safe file modification engine. Every operation enforces workspace containment, refuses to overwrite unsaved
/// editor buffers, requires a fresh read baseline before modifying an existing file, detects external hash conflicts,
/// preserves encoding/BOM/line endings, takes a checkpoint before the first write of a task, writes atomically and
/// records the change (with the original backup) for verification, diffing and rollback.
/// </summary>
public sealed class WorkspaceEditingService
{
    private readonly IWorkspaceChangeManager _changes;
    private readonly IWorkspaceCheckpointService _checkpoints;
    private readonly ILogger<WorkspaceEditingService> _logger;
    private readonly WorkspaceReadTracker? _readTracker;
    private readonly IUnsavedBufferProvider? _unsavedBuffers;

    public WorkspaceEditingService(
        IWorkspaceChangeManager changes,
        IWorkspaceCheckpointService checkpoints,
        ILogger<WorkspaceEditingService> logger,
        WorkspaceReadTracker? readTracker = null,
        IUnsavedBufferProvider? unsavedBuffers = null)
    {
        _changes = changes ?? throw new ArgumentNullException(nameof(changes));
        _checkpoints = checkpoints ?? throw new ArgumentNullException(nameof(checkpoints));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _readTracker = readTracker;
        _unsavedBuffers = unsavedBuffers;
    }

    public async Task<FileEditResult> CreateFileAsync(
        string workspaceRoot,
        string path,
        string content,
        string? taskId,
        CancellationToken cancellationToken = default,
        bool allowOutsideWorkspace = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            var resolver = new WorkspacePathResolver(workspaceRoot, allowOutsideWorkspace);
            var root = resolver.Root;
            var fullPath = resolver.Resolve(path);
            var relative = resolver.ToRelativeOrAbsolute(fullPath);

            if (Directory.Exists(fullPath))
            {
                return FileEditResult.Fail("is_directory", $"'{relative}' is a directory; create_file can only create files.");
            }

            if (File.Exists(fullPath))
            {
                return FileEditResult.Fail(
                    "already_exists",
                    $"'{relative}' already exists. Use write_file, edit_file or replace_text to modify it instead of overwriting it with create_file.");
            }

            if (HasUnsavedBuffer(root, fullPath))
            {
                return FileEditResult.Fail(
                    "unsaved_user_edits",
                    $"'{relative}' has unsaved editor changes. Save or discard them before creating the file.");
            }

            if (content.Contains('\0'))
            {
                return FileEditResult.Fail("invalid_content", "The content contains a NUL character, which is not valid text.");
            }

            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
            if (bytes.Length > TextFileCodec.MaximumTextBytes)
            {
                return FileEditResult.Fail(
                    "file_too_large",
                    $"The new content for '{relative}' is {bytes.Length} bytes; files are limited to {TextFileCodec.MaximumTextBytes} bytes.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var checkpoint = await _checkpoints.EnsureCheckpointAsync(root, taskId, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            // Re-validate after creating parent directories so a reparse point cannot redirect the write.
            fullPath = resolver.Resolve(path);
            try
            {
                AtomicFileWriter.WriteAllBytes(fullPath, bytes, overwrite: false);
            }
            catch (IOException) when (File.Exists(fullPath))
            {
                return FileEditResult.Fail("already_exists", $"'{relative}' was created by another process; it was not overwritten.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var modifiedSha = FileHashes.Sha256(bytes);
            var diff = UnifiedDiff.Generate(null, content, relative);
            var lineCount = TextFileCodec.SplitLines(content).Length;
            var now = DateTimeOffset.UtcNow;
            var record = await _changes.RecordAsync(
                root,
                new FileChangeRecord
                {
                    RelativePath = relative,
                    Operation = FileChangeOperation.Create,
                    Status = FileChangeStatus.Applied,
                    OriginalContent = null,
                    OriginalSha256 = null,
                    ModifiedContent = content,
                    ModifiedSha256 = modifiedSha,
                    CurrentSha256 = modifiedSha,
                    CheckpointId = checkpoint.Id,
                    TaskId = NormalizeTaskId(taskId),
                    AppliedAt = now,
                    UnifiedDiff = diff,
                    Summary = $"Created {relative} ({lineCount} line(s), {bytes.Length} bytes).",
                },
                originalBytes: null,
                cancellationToken).ConfigureAwait(false);

            _readTracker?.RecordRead(taskId, fullPath, modifiedSha);
            _logger.LogInformation("Created {RelativePath} ({Bytes} bytes), change {ChangeId}.", relative, bytes.Length, record.Id);
            var (added, removed) = UnifiedDiff.CountChanges(diff);
            return new FileEditResult
            {
                Success = true,
                Change = record,
                RelativePath = relative,
                UnifiedDiff = diff,
                LinesAdded = added,
                LinesRemoved = removed,
                LineCount = lineCount,
                Sha256 = modifiedSha,
                Note = $"Created '{relative}' ({bytes.Length} bytes).",
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return FromException(ex, path);
        }
    }

    public async Task<FileEditResult> WriteFileAsync(
        string workspaceRoot,
        string path,
        string content,
        string? expectedSha256,
        string? taskId,
        CancellationToken cancellationToken = default,
        bool allowOutsideWorkspace = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            var prepared = await PrepareExistingAsync(workspaceRoot, path, allowOutsideWorkspace, cancellationToken).ConfigureAwait(false);
            if (prepared.Failure is not null)
            {
                return prepared.Failure;
            }

            var existing = prepared.File!;
            var baselineFailure = await ValidateBaselineAsync(existing, expectedSha256, taskId, FileChangeOperation.Write, cancellationToken).ConfigureAwait(false);
            if (baselineFailure is not null)
            {
                return baselineFailure;
            }

            var newText = TextFileCodec.ConvertLineEndings(content, TextFileCodec.UsesCrLf(existing.Text));
            return await ApplyExistingAsync(existing, newText, FileChangeOperation.Write, taskId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return FromException(ex, path);
        }
    }

    public async Task<FileEditResult> EditFileAsync(
        string workspaceRoot,
        string path,
        string oldText,
        string newText,
        bool replaceAll,
        string? expectedSha256,
        string? taskId,
        CancellationToken cancellationToken = default,
        bool allowOutsideWorkspace = false)
    {
        ArgumentNullException.ThrowIfNull(oldText);
        ArgumentNullException.ThrowIfNull(newText);
        try
        {
            var prepared = await PrepareExistingAsync(workspaceRoot, path, allowOutsideWorkspace, cancellationToken).ConfigureAwait(false);
            if (prepared.Failure is not null)
            {
                return prepared.Failure;
            }

            var existing = prepared.File!;
            var baselineFailure = await ValidateBaselineAsync(existing, expectedSha256, taskId, FileChangeOperation.Edit, cancellationToken).ConfigureAwait(false);
            if (baselineFailure is not null)
            {
                return baselineFailure;
            }

            var crlf = TextFileCodec.UsesCrLf(existing.Text);
            var normalizedOld = TextFileCodec.ConvertLineEndings(oldText, crlf);
            if (normalizedOld.Length == 0)
            {
                return FileEditResult.Fail("invalid_arguments", "Argument 'old_text' must not be empty.");
            }

            var occurrences = CountOccurrences(existing.Text, normalizedOld);
            if (occurrences == 0)
            {
                return FileEditResult.Fail(
                    "text_not_found",
                    $"The text to replace was not found in '{existing.RelativePath}'. Read the file again and copy the exact text, including whitespace.");
            }

            if (occurrences > 1 && !replaceAll)
            {
                return FileEditResult.Fail(
                    "text_not_unique",
                    $"The text to replace occurs {occurrences} times in '{existing.RelativePath}'. Include more surrounding context to make it unique, or use replace_text.");
            }

            var normalizedNew = TextFileCodec.ConvertLineEndings(newText, crlf);
            var updated = ReplaceOccurrences(existing.Text, normalizedOld, normalizedNew, replaceAll ? occurrences : 1);
            return await ApplyExistingAsync(existing, updated, FileChangeOperation.Edit, taskId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return FromException(ex, path);
        }
    }

    public async Task<FileEditResult> ReplaceTextAsync(
        string workspaceRoot,
        string path,
        string searchText,
        string replacement,
        string? expectedSha256,
        string? taskId,
        CancellationToken cancellationToken = default,
        bool allowOutsideWorkspace = false)
    {
        ArgumentNullException.ThrowIfNull(searchText);
        ArgumentNullException.ThrowIfNull(replacement);
        try
        {
            var prepared = await PrepareExistingAsync(workspaceRoot, path, allowOutsideWorkspace, cancellationToken).ConfigureAwait(false);
            if (prepared.Failure is not null)
            {
                return prepared.Failure;
            }

            var existing = prepared.File!;
            if (searchText.Length == 0)
            {
                return FileEditResult.Fail("invalid_arguments", "Argument 'search_text' must not be empty.");
            }

            var baselineFailure = await ValidateBaselineAsync(existing, expectedSha256, taskId, FileChangeOperation.ReplaceText, cancellationToken).ConfigureAwait(false);
            if (baselineFailure is not null)
            {
                return baselineFailure;
            }

            var crlf = TextFileCodec.UsesCrLf(existing.Text);
            var normalizedSearch = TextFileCodec.ConvertLineEndings(searchText, crlf);
            var occurrences = CountOccurrences(existing.Text, normalizedSearch);
            if (occurrences == 0)
            {
                return FileEditResult.Fail(
                    "text_not_found",
                    $"The text to replace was not found in '{existing.RelativePath}'. Read the file again and copy the exact text, including whitespace.");
            }

            var normalizedReplacement = TextFileCodec.ConvertLineEndings(replacement, crlf);
            var updated = ReplaceOccurrences(existing.Text, normalizedSearch, normalizedReplacement, occurrences);
            return await ApplyExistingAsync(existing, updated, FileChangeOperation.ReplaceText, taskId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return FromException(ex, path);
        }
    }

    /// <summary>
    /// Deletes a file. Callers (the delete_file tool) must obtain explicit user approval first; this method performs
    /// the deletion, keeps the original bytes for rollback and records the change.
    /// </summary>
    public async Task<FileEditResult> DeleteFileAsync(
        string workspaceRoot,
        string path,
        string? taskId,
        CancellationToken cancellationToken = default,
        bool allowOutsideWorkspace = false)
    {
        try
        {
            var resolver = new WorkspacePathResolver(workspaceRoot, allowOutsideWorkspace);
            var root = resolver.Root;
            var fullPath = resolver.Resolve(path);
            var relative = resolver.ToRelativeOrAbsolute(fullPath);

            if (Directory.Exists(fullPath))
            {
                return FileEditResult.Fail("is_directory", $"'{relative}' is a directory; delete_file only removes single files.");
            }

            if (!File.Exists(fullPath))
            {
                return FileEditResult.Fail("not_found", $"File '{relative}' was not found in the workspace.");
            }

            if (HasUnsavedBuffer(root, fullPath))
            {
                return FileEditResult.Fail(
                    "unsaved_user_edits",
                    $"'{relative}' has unsaved editor changes. Save or discard them before deleting the file.");
            }

            var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            var originalSha = FileHashes.Sha256(bytes);
            string? originalText = TryDecodeText(bytes);

            cancellationToken.ThrowIfCancellationRequested();
            var checkpoint = await _checkpoints.EnsureCheckpointAsync(root, taskId, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            fullPath = resolver.Resolve(path);
            File.Delete(fullPath);

            var diff = originalText is null ? null : UnifiedDiff.Generate(originalText, null, relative);
            var now = DateTimeOffset.UtcNow;
            var record = await _changes.RecordAsync(
                root,
                new FileChangeRecord
                {
                    RelativePath = relative,
                    Operation = FileChangeOperation.Delete,
                    Status = FileChangeStatus.Applied,
                    OriginalContent = originalText,
                    OriginalSha256 = originalSha,
                    ModifiedContent = null,
                    ModifiedSha256 = null,
                    CurrentSha256 = null,
                    CheckpointId = checkpoint.Id,
                    TaskId = NormalizeTaskId(taskId),
                    AppliedAt = now,
                    UnifiedDiff = diff,
                    Summary = $"Deleted {relative} ({bytes.Length} bytes).",
                },
                bytes,
                cancellationToken).ConfigureAwait(false);

            _readTracker?.Forget(taskId, fullPath);
            _logger.LogWarning("Deleted {RelativePath} ({Bytes} bytes), change {ChangeId}; original kept for rollback.", relative, bytes.Length, record.Id);
            var (added, removed) = UnifiedDiff.CountChanges(diff);
            return new FileEditResult
            {
                Success = true,
                Change = record,
                RelativePath = relative,
                UnifiedDiff = diff,
                LinesAdded = added,
                LinesRemoved = removed,
                LineCount = 0,
                Sha256 = null,
                Note = $"Deleted '{relative}' ({bytes.Length} bytes). The original content was backed up for rollback.",
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return FromException(ex, path);
        }
    }

    /// <summary>Records a refused deletion in the change journal (status <c>Rejected</c>) without touching the disk.</summary>
    public async Task<FileEditResult> RecordRejectedDeleteAsync(
        string workspaceRoot,
        string path,
        string? taskId,
        string? reason,
        CancellationToken cancellationToken = default,
        bool allowOutsideWorkspace = false)
    {
        try
        {
            var resolver = new WorkspacePathResolver(workspaceRoot, allowOutsideWorkspace);
            var root = resolver.Root;
            var fullPath = resolver.Resolve(path);
            var relative = resolver.ToRelativeOrAbsolute(fullPath);
            var exists = File.Exists(fullPath) && !Directory.Exists(fullPath);
            byte[]? bytes = null;
            if (exists)
            {
                bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            }

            var originalText = bytes is null ? null : TryDecodeText(bytes);
            var originalSha = bytes is null ? null : FileHashes.Sha256(bytes);
            var message = string.IsNullOrWhiteSpace(reason)
                ? $"Deletion of '{relative}' was denied: explicit user approval is required and was not granted."
                : $"Deletion of '{relative}' was denied: {reason.Trim()}";

            var record = await _changes.RecordAsync(
                root,
                new FileChangeRecord
                {
                    RelativePath = relative,
                    Operation = FileChangeOperation.Delete,
                    Status = FileChangeStatus.Rejected,
                    OriginalContent = originalText,
                    OriginalSha256 = originalSha,
                    ModifiedContent = null,
                    ModifiedSha256 = null,
                    CurrentSha256 = originalSha,
                    TaskId = NormalizeTaskId(taskId),
                    UnifiedDiff = originalText is null ? null : UnifiedDiff.Generate(originalText, null, relative),
                    Summary = $"Deletion of {relative} was rejected; the file was not modified.",
                    Error = message,
                },
                originalBytes: null,
                cancellationToken).ConfigureAwait(false);

            _logger.LogWarning("Deletion of {RelativePath} was denied: {Reason}", relative, reason ?? "(no reason)");
            var failure = FileEditResult.Fail("approval_denied", message);
            return failure with { Change = record, RelativePath = relative };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return FromException(ex, path);
        }
    }

    /// <summary>Loads a workspace file for display in the embedded editor.</summary>
    public async Task<EditorFileLoadResult> LoadEditorFileAsync(
        string workspaceRoot,
        string path,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var resolver = new WorkspacePathResolver(workspaceRoot);
            var fullPath = resolver.Resolve(path);
            var relative = WorkspaceEnumeration.ToRelative(resolver.Root, fullPath);

            if (Directory.Exists(fullPath))
            {
                return EditorFileLoadResult.Fail("is_directory", $"'{relative}' is a directory and cannot be opened in the text editor.", relative, fullPath);
            }

            if (!File.Exists(fullPath))
            {
                return new EditorFileLoadResult
                {
                    Success = true,
                    RelativePath = relative,
                    FullPath = fullPath,
                    Exists = false,
                    Content = string.Empty,
                    Sha256 = null,
                    EncodingName = "UTF-8",
                    HasBom = false,
                    SizeBytes = 0,
                };
            }

            var info = new FileInfo(fullPath);
            if (info.Length > TextFileCodec.MaximumTextBytes)
            {
                return EditorFileLoadResult.Fail(
                    "file_too_large",
                    $"'{relative}' is {info.Length} bytes; the editor supports text files up to {TextFileCodec.MaximumTextBytes} bytes.",
                    relative,
                    fullPath);
            }

            var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            DecodedTextFile decoded;
            try
            {
                decoded = TextFileCodec.Decode(bytes);
            }
            catch (NotSupportedException ex)
            {
                var code = TextFileCodec.LooksBinary(bytes) ? "binary_file" : "unsupported_encoding";
                return EditorFileLoadResult.Fail(code, $"'{relative}' cannot be opened in the text editor: {ex.Message}", relative, fullPath);
            }

            return new EditorFileLoadResult
            {
                Success = true,
                RelativePath = relative,
                FullPath = fullPath,
                Exists = true,
                Content = decoded.Text,
                Sha256 = FileHashes.Sha256(bytes),
                EncodingName = TextFileCodec.EncodingDisplayName(decoded.Encoding),
                HasBom = decoded.HasBom,
                SizeBytes = bytes.Length,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            var failure = FromException(ex, path);
            return EditorFileLoadResult.Fail(failure.ErrorCode ?? "error", failure.ErrorMessage ?? "Could not load the file.");
        }
    }

    /// <summary>
    /// Saves an editor buffer. The caller passes the disk hash the buffer was loaded from; if the file changed on disk
    /// since then the save is refused as a conflict so external edits are never silently overwritten.
    /// </summary>
    public async Task<FileEditResult> SaveEditorAsync(
        string workspaceRoot,
        string path,
        string content,
        string? baseSha256,
        string? taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            var resolver = new WorkspacePathResolver(workspaceRoot);
            var root = resolver.Root;
            var fullPath = resolver.Resolve(path);
            var relative = WorkspaceEnumeration.ToRelative(root, fullPath);

            if (Directory.Exists(fullPath))
            {
                return FileEditResult.Fail("is_directory", $"'{relative}' is a directory.");
            }

            var exists = File.Exists(fullPath);
            string? diskHash = null;
            byte[]? diskBytes = null;
            if (exists)
            {
                diskBytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
                diskHash = FileHashes.Sha256(diskBytes);
            }

            var expectedBase = string.IsNullOrWhiteSpace(baseSha256) ? null : baseSha256.Trim();
            if (!string.Equals(expectedBase, diskHash, StringComparison.OrdinalIgnoreCase))
            {
                var message = await RecordEditorConflictAsync(
                    root,
                    relative,
                    exists,
                    diskBytes,
                    diskHash,
                    taskId,
                    $"The file changed on disk since it was opened in the editor (expected {Short(expectedBase)}, found {Short(diskHash)}). Reopen the file or merge the external changes before saving.",
                    cancellationToken).ConfigureAwait(false);
                return FileEditResult.Fail("conflict", message) with { RelativePath = relative };
            }

            string newText;
            byte[] newBytes;
            if (exists)
            {
                DecodedTextFile decoded;
                try
                {
                    decoded = TextFileCodec.Decode(diskBytes!);
                }
                catch (NotSupportedException ex)
                {
                    return FileEditResult.Fail("unsupported_encoding", $"'{relative}' cannot be saved as text: {ex.Message}");
                }

                if (string.Equals(content, decoded.Text, StringComparison.Ordinal))
                {
                    return FileEditResult.Fail("no_change", $"'{relative}' has no changes to save.");
                }

                var usesCrLf = TextFileCodec.UsesCrLf(decoded.Text);
                var candidate = content;
                // Keep the buffer's existing line ending style unless the user changed the ending style consistently.
                if (usesCrLf != TextFileCodec.UsesCrLf(candidate) && candidate.Contains('\n'))
                {
                    candidate = candidate.Replace("\r\n", "\n", StringComparison.Ordinal);
                    if (usesCrLf)
                    {
                        candidate = candidate.Replace("\n", "\r\n", StringComparison.Ordinal);
                    }
                }

                newText = candidate;
                newBytes = TextFileCodec.Encode(newText, decoded.Encoding, decoded.HasBom);
            }
            else
            {
                if (content.Contains('\0'))
                {
                    return FileEditResult.Fail("invalid_content", "The content contains a NUL character, which is not valid text.");
                }

                newText = content;
                newBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(newText);
            }

            if (newBytes.Length > TextFileCodec.MaximumTextBytes)
            {
                return FileEditResult.Fail(
                    "file_too_large",
                    $"The content for '{relative}' is {newBytes.Length} bytes; files are limited to {TextFileCodec.MaximumTextBytes} bytes.");
            }

            if (exists && string.Equals(newText, TextFileCodec.Decode(diskBytes!).Text, StringComparison.Ordinal))
            {
                return FileEditResult.Fail("no_change", $"'{relative}' has no changes to save.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var effectiveTaskId = string.IsNullOrWhiteSpace(taskId)
                ? "editor-" + DateTime.Now.ToString("yyyyMMdd-HHmm", System.Globalization.CultureInfo.InvariantCulture)
                : taskId;
            var checkpoint = await _checkpoints.EnsureCheckpointAsync(root, effectiveTaskId, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            fullPath = resolver.Resolve(path);
            AtomicFileWriter.WriteAllBytes(fullPath, newBytes, overwrite: exists);

            var modifiedSha = FileHashes.Sha256(newBytes);
            var originalText = exists ? TryDecodeText(diskBytes!) : null;
            var diff = UnifiedDiff.Generate(originalText, newText, relative);
            var operation = exists ? FileChangeOperation.EditorSave : FileChangeOperation.Create;
            var record = await _changes.RecordAsync(
                root,
                new FileChangeRecord
                {
                    RelativePath = relative,
                    Operation = operation,
                    Status = FileChangeStatus.Applied,
                    OriginalContent = originalText,
                    OriginalSha256 = exists ? diskHash : null,
                    ModifiedContent = newText,
                    ModifiedSha256 = modifiedSha,
                    CurrentSha256 = modifiedSha,
                    CheckpointId = checkpoint.Id,
                    TaskId = effectiveTaskId,
                    AppliedAt = DateTimeOffset.UtcNow,
                    UnifiedDiff = diff,
                    Summary = exists
                        ? $"Saved '{relative}' from the editor ({newBytes.Length} bytes)."
                        : $"Created '{relative}' from the editor ({newBytes.Length} bytes).",
                },
                originalBytes: exists ? diskBytes : null,
                cancellationToken).ConfigureAwait(false);

            _readTracker?.RecordRead(effectiveTaskId, fullPath, modifiedSha);
            _logger.LogInformation("Editor saved {RelativePath} ({Bytes} bytes), change {ChangeId}.", relative, newBytes.Length, record.Id);
            var (added, removed) = UnifiedDiff.CountChanges(diff);
            return new FileEditResult
            {
                Success = true,
                Change = record,
                RelativePath = relative,
                UnifiedDiff = diff,
                LinesAdded = added,
                LinesRemoved = removed,
                LineCount = TextFileCodec.SplitLines(newText).Length,
                Sha256 = modifiedSha,
                Note = $"Saved '{relative}' ({newBytes.Length} bytes).",
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return FromException(ex, path);
        }
    }

    private async Task<string> RecordEditorConflictAsync(
        string root,
        string relative,
        bool exists,
        byte[]? diskBytes,
        string? diskHash,
        string? taskId,
        string message,
        CancellationToken cancellationToken)
    {
        var originalText = exists ? TryDecodeText(diskBytes!) : null;
        await _changes.RecordAsync(
            root,
            new FileChangeRecord
            {
                RelativePath = relative,
                Operation = FileChangeOperation.EditorSave,
                Status = FileChangeStatus.Conflict,
                OriginalContent = originalText,
                OriginalSha256 = diskHash,
                ModifiedContent = null,
                ModifiedSha256 = null,
                CurrentSha256 = diskHash,
                TaskId = NormalizeTaskId(taskId),
                Summary = $"Editor save of {relative} was blocked by a conflict; the file on disk was not overwritten.",
                Error = message,
            },
            originalBytes: null,
            cancellationToken).ConfigureAwait(false);
        return message;
    }

    private async Task<(PreparedExisting? File, FileEditResult? Failure)> PrepareExistingAsync(
        string workspaceRoot,
        string path,
        bool allowOutsideWorkspace,
        CancellationToken cancellationToken)
    {
        var resolver = new WorkspacePathResolver(workspaceRoot, allowOutsideWorkspace);
        var root = resolver.Root;
        var fullPath = resolver.Resolve(path);
        var relative = resolver.ToRelativeOrAbsolute(fullPath);

        if (Directory.Exists(fullPath))
        {
            return (null, FileEditResult.Fail("is_directory", $"'{relative}' is a directory, not a file."));
        }

        if (!File.Exists(fullPath))
        {
            return (null, FileEditResult.Fail(
                "not_found",
                $"File '{relative}' was not found. Use create_file to create a new file; write_file and edit_file only modify existing files."));
        }

        if (HasUnsavedBuffer(root, fullPath))
        {
            return (null, FileEditResult.Fail(
                "unsaved_user_edits",
                $"'{relative}' has unsaved editor changes. Ask the user to save or revert them before modifying the file."));
        }

        var info = new FileInfo(fullPath);
        if (info.Length > TextFileCodec.MaximumTextBytes)
        {
            return (null, FileEditResult.Fail(
                "file_too_large",
                $"'{relative}' is {info.Length} bytes; files are limited to {TextFileCodec.MaximumTextBytes} bytes."));
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        DecodedTextFile decoded;
        try
        {
            decoded = TextFileCodec.Decode(bytes);
        }
        catch (NotSupportedException ex)
        {
            var code = TextFileCodec.LooksBinary(bytes) ? "binary_file" : "unsupported_encoding";
            return (null, FileEditResult.Fail(code, $"'{relative}' cannot be edited as text: {ex.Message}"));
        }

        var prepared = new PreparedExisting(
            root,
            fullPath,
            relative,
            bytes,
            decoded.Text,
            decoded.Encoding,
            decoded.HasBom,
            FileHashes.Sha256(bytes),
            allowOutsideWorkspace);
        return (prepared, null);
    }

    private async Task<FileEditResult?> ValidateBaselineAsync(
        PreparedExisting existing,
        string? expectedSha256,
        string? taskId,
        FileChangeOperation operation,
        CancellationToken cancellationToken)
    {
        var expected = string.IsNullOrWhiteSpace(expectedSha256) ? null : expectedSha256.Trim().ToLowerInvariant();
        if (expected is not null)
        {
            if (!FileHashes.IsValid(expected))
            {
                return FileEditResult.Fail("invalid_arguments", "Argument 'expected_sha256' must be a 64-character hex SHA-256 hash.");
            }

            if (!string.Equals(expected, existing.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                var message = $"Conflict: '{existing.RelativePath}' changed since it was inspected (expected sha256 {Short(expected)}, found {Short(existing.Sha256)} on disk). Read the file again before modifying it.";
                return await RecordConflictAsync(existing, operation, taskId, message, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }

        if (_readTracker is null)
        {
            return null;
        }

        if (!_readTracker.TryGetBaseline(taskId, existing.FullPath, out var baseline))
        {
            return FileEditResult.Fail(
                "read_required",
                $"Read '{existing.RelativePath}' with read_file in this task before modifying it, or pass expected_sha256 with the hash you inspected.");
        }

        if (!string.Equals(baseline, existing.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            var message = $"Conflict: '{existing.RelativePath}' changed on disk after it was read (baseline sha256 {Short(baseline)}, found {Short(existing.Sha256)}). Read the file again; the file was not modified.";
            return await RecordConflictAsync(existing, operation, taskId, message, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<FileEditResult> RecordConflictAsync(
        PreparedExisting existing,
        FileChangeOperation operation,
        string? taskId,
        string message,
        CancellationToken cancellationToken)
    {
        var record = await _changes.RecordAsync(
            existing.Root,
            new FileChangeRecord
            {
                RelativePath = existing.RelativePath,
                Operation = operation,
                Status = FileChangeStatus.Conflict,
                OriginalContent = existing.Text,
                OriginalSha256 = existing.Sha256,
                ModifiedContent = null,
                ModifiedSha256 = null,
                CurrentSha256 = existing.Sha256,
                TaskId = NormalizeTaskId(taskId),
                Summary = $"Modification of {existing.RelativePath} was blocked by a conflict; the file was not modified.",
                Error = message,
            },
            originalBytes: null,
            cancellationToken).ConfigureAwait(false);

        _logger.LogWarning("Conflict while modifying {RelativePath} ({Operation}): {Message}", existing.RelativePath, operation, message);
        return FileEditResult.Fail("conflict", message) with
        {
            Change = record,
            RelativePath = existing.RelativePath,
        };
    }

    private async Task<FileEditResult> ApplyExistingAsync(
        PreparedExisting existing,
        string newText,
        FileChangeOperation operation,
        string? taskId,
        CancellationToken cancellationToken)
    {
        if (newText.Contains('\0'))
        {
            return FileEditResult.Fail("invalid_content", "The new content contains a NUL character, which is not valid text.");
        }

        if (string.Equals(newText, existing.Text, StringComparison.Ordinal))
        {
            return FileEditResult.Fail("no_change", $"The operation would not change '{existing.RelativePath}'.");
        }

        var newBytes = TextFileCodec.Encode(newText, existing.Encoding, existing.HasBom);
        if (newBytes.Length > TextFileCodec.MaximumTextBytes)
        {
            return FileEditResult.Fail(
                "file_too_large",
                $"The updated content for '{existing.RelativePath}' is {newBytes.Length} bytes; files are limited to {TextFileCodec.MaximumTextBytes} bytes.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var checkpoint = await _checkpoints.EnsureCheckpointAsync(existing.Root, taskId, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        // Re-validate containment/reparse immediately before writing, after the checkpoint, so a link
        // swapped in since the file was prepared cannot redirect the write outside the workspace.
        try
        {
            var revalidated = new WorkspacePathResolver(existing.Root, existing.AllowOutsideWorkspace).Resolve(existing.RelativePath);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(revalidated, existing.FullPath, comparison))
            {
                return FileEditResult.Fail(
                    "access_denied",
                    $"Access denied: '{existing.RelativePath}' no longer resolves to the same workspace path; the edit was not applied.");
            }
        }
        catch (WorkspaceAccessException ex)
        {
            return FileEditResult.Fail("access_denied", ex.Message);
        }

        AtomicFileWriter.WriteAllBytes(existing.FullPath, newBytes, overwrite: true);

        var modifiedSha = FileHashes.Sha256(newBytes);
        var diff = UnifiedDiff.Generate(existing.Text, newText, existing.RelativePath);
        var now = DateTimeOffset.UtcNow;
        var summary = operation switch
        {
            FileChangeOperation.Write => $"Wrote {existing.RelativePath} ({newBytes.Length} bytes).",
            FileChangeOperation.Edit => $"Edited {existing.RelativePath} ({newBytes.Length} bytes).",
            FileChangeOperation.ReplaceText => $"Replaced text in {existing.RelativePath} ({newBytes.Length} bytes).",
            _ => $"Modified {existing.RelativePath} ({newBytes.Length} bytes).",
        };
        var record = await _changes.RecordAsync(
            existing.Root,
            new FileChangeRecord
            {
                RelativePath = existing.RelativePath,
                Operation = operation,
                Status = FileChangeStatus.Applied,
                OriginalContent = existing.Text,
                OriginalSha256 = existing.Sha256,
                ModifiedContent = newText,
                ModifiedSha256 = modifiedSha,
                CurrentSha256 = modifiedSha,
                CheckpointId = checkpoint.Id,
                TaskId = NormalizeTaskId(taskId),
                AppliedAt = now,
                UnifiedDiff = diff,
                Summary = summary,
            },
            existing.Bytes,
            cancellationToken).ConfigureAwait(false);

        _readTracker?.RecordRead(taskId, existing.FullPath, modifiedSha);
        _logger.LogInformation("Applied {Operation} to {RelativePath} ({Bytes} bytes), change {ChangeId}.", operation, existing.RelativePath, newBytes.Length, record.Id);
        var (added, removed) = UnifiedDiff.CountChanges(diff);
        return new FileEditResult
        {
            Success = true,
            Change = record,
            RelativePath = existing.RelativePath,
            UnifiedDiff = diff,
            LinesAdded = added,
            LinesRemoved = removed,
            LineCount = TextFileCodec.SplitLines(newText).Length,
            Sha256 = modifiedSha,
            Note = summary,
        };
    }

    private bool HasUnsavedBuffer(string workspaceRoot, string fullPath) =>
        _unsavedBuffers?.TryGetUnsavedBuffer(workspaceRoot, fullPath, out _) == true;

    private static bool IsExpected(Exception ex) =>
        ex is WorkspaceAccessException or IOException or UnauthorizedAccessException or NotSupportedException;

    private static FileEditResult FromException(Exception ex, string path)
    {
        return ex switch
        {
            WorkspaceAccessException => FileEditResult.Fail("access_denied", ex.Message),
            UnauthorizedAccessException => FileEditResult.Fail("access_denied", $"Access was denied for '{path}': {ex.Message}"),
            NotSupportedException => FileEditResult.Fail("unsupported_encoding", ex.Message),
            IOException => FileEditResult.Fail("io_error", $"The file system operation failed for '{path}': {ex.Message}"),
            _ => FileEditResult.Fail("tool_error", ex.Message),
        };
    }

    private static string? TryDecodeText(byte[] bytes)
    {
        if (bytes.Length > TextFileCodec.MaximumTextBytes)
        {
            return null;
        }

        try
        {
            return TextFileCodec.Decode(bytes).Text;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static int CountOccurrences(string text, string search)
    {
        var count = 0;
        var index = 0;
        while (index <= text.Length - search.Length)
        {
            var found = text.IndexOf(search, index, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            count++;
            index = found + search.Length;
        }

        return count;
    }

    private static string ReplaceOccurrences(string text, string search, string replacement, int maxReplacements)
    {
        var builder = new StringBuilder(text.Length + Math.Max(0, replacement.Length - search.Length) * maxReplacements);
        var index = 0;
        var replaced = 0;
        while (replaced < maxReplacements && index <= text.Length - search.Length)
        {
            var found = text.IndexOf(search, index, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            builder.Append(text, index, found - index);
            builder.Append(replacement);
            index = found + search.Length;
            replaced++;
        }

        builder.Append(text, index, text.Length - index);
        return builder.ToString();
    }

    private static string? NormalizeTaskId(string? taskId) => string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();

    private static string Short(string? hash) => string.IsNullOrEmpty(hash) ? "(none)" : hash.Length <= 12 ? hash : hash[..12];

    private sealed record PreparedExisting(
        string Root,
        string FullPath,
        string RelativePath,
        byte[] Bytes,
        string Text,
        Encoding Encoding,
        bool HasBom,
        string Sha256,
        bool AllowOutsideWorkspace);
}
