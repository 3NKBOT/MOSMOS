using System.Diagnostics;
using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Tests.Tools;

public sealed class EditingBoundaryTests
{
    [Fact]
    public async Task CreateFile_WithPathOutsideWorkspace_IsRejectedWithoutWriting()
    {
        using var host = new EditingTestHost();
        var outside = Path.Combine(Path.GetDirectoryName(host.WorkspaceRoot)!, "outside.txt");
        string[] rejectedPaths =
        [
            "../outside.txt",
            "..\\outside.txt",
            "nested/../../outside.txt",
            outside,
            "CON",
            "nul.txt",
            "README.md:stream",
        ];

        foreach (var path in rejectedPaths)
        {
            var result = await host.CallAsync("create_file", new { path, content = "escaped" });
            Assert.False(result.Success, $"create_file accepted '{path}'.");
            Assert.Equal("access_denied", result.ErrorCode);
        }

        Assert.False(File.Exists(outside));
        Assert.False(File.Exists(Path.Combine(host.WorkspaceRoot, "CON")));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
    }

    [Fact]
    public async Task WriteEditReplaceAndDelete_WithEscapingPath_AreRejectedWithoutTouchingOutsideFileOrAskingForApproval()
    {
        using var host = new EditingTestHost();
        var outside = Path.Combine(Path.GetDirectoryName(host.WorkspaceRoot)!, "outside.txt");
        await File.WriteAllTextAsync(outside, "outside original\n");
        var originalHash = FileHashes.Sha256OfText("outside original\n");

        var write = await host.CallAsync("write_file", new { path = "../outside.txt", content = "hacked\n", expected_sha256 = originalHash });
        var edit = await host.CallAsync("edit_file", new { path = "../outside.txt", old_text = "outside", new_text = "hacked", expected_sha256 = originalHash });
        var replace = await host.CallAsync("replace_text", new { path = "../outside.txt", search_text = "outside", replacement = "hacked", expected_sha256 = originalHash });
        var approvalCalled = false;
        var delete = await host.CallAsync(
            "delete_file",
            new { path = "../outside.txt" },
            approval: (_, _) =>
            {
                approvalCalled = true;
                return Task.FromResult(ToolApprovalDecision.Allow);
            });

        foreach (var result in new[] { write, edit, replace, delete })
        {
            Assert.False(result.Success, result.Content);
            Assert.Equal("access_denied", result.ErrorCode);
        }

        Assert.False(approvalCalled);
        Assert.Equal("outside original\n", await File.ReadAllTextAsync(outside));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
    }

    [Fact]
    public async Task FullAccess_AllowsExternalFilesButStillEnforcesSafetyAndProtectedPaths()
    {
        using var host = new EditingTestHost();
        var externalRoot = Path.Combine(Path.GetDirectoryName(host.WorkspaceRoot)!, "external");
        Directory.CreateDirectory(externalRoot);
        var outside = Path.Combine(externalRoot, "outside.txt");

        var created = await host.CallAsync(
            "create_file",
            new { path = outside, content = "hello\n" },
            allowOutsideWorkspace: true);
        Assert.True(created.Success, created.ErrorMessage);
        Assert.Equal("hello\n", await File.ReadAllTextAsync(outside));

        var changes = host.Changes.GetChanges(host.WorkspaceRoot);
        var createChange = Assert.Single(changes, item => item.Operation == FileChangeOperation.Create);
        Assert.Equal(Path.GetFullPath(outside).Replace('\\', '/'), createChange.RelativePath);

        var read = await host.CallAsync("read_file", new { path = outside }, allowOutsideWorkspace: true);
        Assert.True(read.Success, read.ErrorMessage);
        Assert.Contains("hello", read.Content, StringComparison.Ordinal);

        var edited = await host.CallAsync(
            "edit_file",
            new { path = outside, old_text = "hello", new_text = "world" },
            allowOutsideWorkspace: true);
        Assert.True(edited.Success, edited.ErrorMessage);
        Assert.Equal("world\n", await File.ReadAllTextAsync(outside));

        foreach (var unsafePath in new[] { "CON", Path.Combine(externalRoot, "nul.txt"), outside + ":stream" })
        {
            var rejected = await host.CallAsync(
                "create_file",
                new { path = unsafePath, content = "bad" },
                allowOutsideWorkspace: true);
            Assert.False(rejected.Success, $"Full access accepted unsafe path '{unsafePath}'.");
            Assert.Equal("access_denied", rejected.ErrorCode);
        }

        var protectedFile = Path.Combine(externalRoot, ".git", "config");
        var protectedResult = await host.CallAsync(
            "create_file",
            new { path = protectedFile, content = "bad" },
            allowOutsideWorkspace: true);
        Assert.False(protectedResult.Success);
        Assert.Equal("protected_path", protectedResult.ErrorCode);
        Assert.False(File.Exists(protectedFile));

        var readOnlyResult = await host.CallAsync(
            "edit_file",
            new { path = outside, old_text = "world", new_text = "blocked" },
            policy: new ToolPermissionPolicy
            {
                ReadOnly = true,
                ProtectedPaths = AppSettingsDefaults.CreateDefaultProtectedPaths(),
            },
            allowOutsideWorkspace: true);
        Assert.False(readOnlyResult.Success);
        Assert.Equal("read_only_restricted", readOnlyResult.ErrorCode);
        Assert.Equal("world\n", await File.ReadAllTextAsync(outside));

        var editChange = Assert.Single(
            host.Changes.GetChanges(host.WorkspaceRoot),
            item => item.Operation == FileChangeOperation.Edit);
        var rollbackEdit = await host.Changes.RollbackChangeAsync(host.WorkspaceRoot, editChange.Id);
        Assert.True(rollbackEdit.Success, rollbackEdit.Message);
        Assert.Equal("hello\n", await File.ReadAllTextAsync(outside));

        var rollbackCreate = await host.Changes.RollbackChangeAsync(host.WorkspaceRoot, createChange.Id);
        Assert.True(rollbackCreate.Success, rollbackCreate.Message);
        Assert.False(File.Exists(outside));
    }

    [Fact]
    public void FullAccess_ResolverStillRejectsExternalLinksAndDeviceSegments()
    {
        using var host = new EditingTestHost();
        var outsideDirectory = Path.Combine(Path.GetDirectoryName(host.WorkspaceRoot)!, "outside-linked");
        Directory.CreateDirectory(outsideDirectory);
        var link = Path.Combine(Path.GetDirectoryName(host.WorkspaceRoot)!, "external-link");
        var resolver = new WorkspacePathResolver(host.WorkspaceRoot, allowOutsideWorkspace: true);

        Assert.Equal(Path.GetFullPath(outsideDirectory), resolver.Resolve(outsideDirectory));
        Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve(Path.Combine(outsideDirectory, "CON")));
        Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve(Path.Combine(outsideDirectory, "file.txt:stream")));

        if (!TryCreateJunction(link, outsideDirectory))
        {
            return;
        }

        try
        {
            Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve(Path.Combine(link, "new.txt")));
        }
        finally
        {
            TryDeleteJunction(link);
        }
    }

    [Fact]
    public async Task LinkingPaths_ThroughAJunctionInsideTheWorkspace_AreRejectedOnWriteAndDelete()
    {
        using var host = new EditingTestHost();
        var outsideDirectory = Path.Combine(Path.GetDirectoryName(host.WorkspaceRoot)!, "outside-dir");
        Directory.CreateDirectory(outsideDirectory);
        var outsideFile = Path.Combine(outsideDirectory, "keep.txt");
        await File.WriteAllTextAsync(outsideFile, "keep\n");
        var link = host.WorkspacePath("linked");
        if (!TryCreateJunction(link, outsideDirectory))
        {
            // Creating junctions can be blocked by host policy; the resolver behaviour is still covered by the
            // lexical tests above when that happens.
            return;
        }

        try
        {
            var resolver = new WorkspacePathResolver(host.WorkspaceRoot);
            Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve("linked/keep.txt"));
            Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve("linked/new.txt"));

            var create = await host.CallAsync("create_file", new { path = "linked/new.txt", content = "escaped" });
            Assert.False(create.Success);
            Assert.Equal("access_denied", create.ErrorCode);

            var write = await host.CallAsync("write_file", new
            {
                path = "linked/keep.txt",
                content = "hacked",
                expected_sha256 = FileHashes.Sha256OfText("keep\n"),
            });
            Assert.False(write.Success);
            Assert.Equal("access_denied", write.ErrorCode);

            var approvalCalled = false;
            var delete = await host.CallAsync(
                "delete_file",
                new { path = "linked/keep.txt" },
                approval: (_, _) =>
                {
                    approvalCalled = true;
                    return Task.FromResult(ToolApprovalDecision.Allow);
                });
            Assert.False(delete.Success);
            Assert.Equal("access_denied", delete.ErrorCode);
            Assert.False(approvalCalled);

            Assert.False(File.Exists(Path.Combine(outsideDirectory, "new.txt")));
            Assert.Equal("keep\n", await File.ReadAllTextAsync(outsideFile));
            Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
        }
        finally
        {
            TryDeleteJunction(link);
        }
    }

    [Fact]
    public async Task WriteFile_RequiresAFreshReadBaselineAndReportsHashConflicts()
    {
        using var host = new EditingTestHost();
        var notes = host.WorkspacePath("notes.txt");
        await File.WriteAllTextAsync(notes, "original\n");

        var unread = await host.CallAsync("write_file", new { path = "notes.txt", content = "new\n" });
        Assert.False(unread.Success);
        Assert.Equal("read_required", unread.ErrorCode);
        Assert.Equal("original\n", await File.ReadAllTextAsync(notes));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));

        var stale = await host.CallAsync("write_file", new
        {
            path = "notes.txt",
            content = "new\n",
            expected_sha256 = new string('0', 64),
        });
        Assert.False(stale.Success);
        Assert.Equal("conflict", stale.ErrorCode);
        Assert.Contains("changed since it was inspected", stale.ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal("original\n", await File.ReadAllTextAsync(notes));
        var conflict = Assert.Single(host.Changes.GetChanges(host.WorkspaceRoot));
        Assert.Equal(FileChangeStatus.Conflict, conflict.Status);
        Assert.Equal(FileChangeOperation.Write, conflict.Operation);
        Assert.Equal("original\n", conflict.OriginalContent);

        var read = await host.ReadAsync("notes.txt");
        Assert.True(read.Success, read.Content);
        var written = await host.CallAsync("write_file", new { path = "notes.txt", content = "new\n" });
        Assert.True(written.Success, written.Content);
        Assert.Equal("new\n", await File.ReadAllTextAsync(notes));
        var changes = host.Changes.GetChanges(host.WorkspaceRoot);
        Assert.Equal(2, changes.Count);
        Assert.Equal(FileChangeStatus.Applied, changes[0].Status);
        Assert.Equal(FileHashes.Sha256OfText("new\n"), changes[0].ModifiedSha256);
    }

    [Fact]
    public async Task WriteAndDelete_AreRejectedWhileTheEditorHoldsAnUnsavedBuffer()
    {
        using var host = new EditingTestHost();
        var notes = host.WorkspacePath("notes.txt");
        await File.WriteAllTextAsync(notes, "original\n");
        host.UnsavedBuffers.Set(host.WorkspaceRoot, notes, "draft in editor\n");

        var write = await host.CallAsync("write_file", new
        {
            path = "notes.txt",
            content = "agent content\n",
            expected_sha256 = FileHashes.Sha256OfText("original\n"),
        });
        Assert.False(write.Success);
        Assert.Equal("unsaved_user_edits", write.ErrorCode);
        Assert.Contains("unsaved editor changes", write.ErrorMessage!, StringComparison.Ordinal);

        var delete = await host.CallAsync(
            "delete_file",
            new { path = "notes.txt" },
            approval: (_, _) => Task.FromResult(ToolApprovalDecision.Allow));
        Assert.False(delete.Success);
        Assert.Equal("unsaved_user_edits", delete.ErrorCode);

        Assert.Equal("original\n", await File.ReadAllTextAsync(notes));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
    }

    [Fact]
    public async Task DeleteFile_WithoutApprovalHandler_IsDeniedRecordedAsRejectedAndKeepsTheFile()
    {
        using var host = new EditingTestHost();
        var victim = host.WorkspacePath("victim.txt");
        await File.WriteAllTextAsync(victim, "important data\n");

        var result = await host.CallAsync("delete_file", new { path = "victim.txt" });

        Assert.False(result.Success);
        Assert.Equal("approval_denied", result.ErrorCode);
        Assert.Contains("No approval handler", result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal("important data\n", await File.ReadAllTextAsync(victim));

        var rejected = Assert.Single(host.Changes.GetChanges(host.WorkspaceRoot));
        Assert.Equal(FileChangeOperation.Delete, rejected.Operation);
        Assert.Equal(FileChangeStatus.Rejected, rejected.Status);
        Assert.Equal("victim.txt", rejected.RelativePath);
        Assert.Equal("important data\n", rejected.OriginalContent);
        Assert.Contains("No approval handler", rejected.Error!, StringComparison.Ordinal);
        Assert.Contains("rejected", rejected.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteFile_WhenUserDeclines_IsRejectedWithTheReasonAndKeepsTheFile()
    {
        using var host = new EditingTestHost();
        var victim = host.WorkspacePath("victim.txt");
        await File.WriteAllTextAsync(victim, "important data\n");

        var result = await host.CallAsync(
            "delete_file",
            new { path = "victim.txt" },
            approval: (_, _) => Task.FromResult(ToolApprovalDecision.Deny("keep it for now")));

        Assert.False(result.Success);
        Assert.Equal("approval_denied", result.ErrorCode);
        Assert.Contains("keep it for now", result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal("important data\n", await File.ReadAllTextAsync(victim));

        var rejected = Assert.Single(host.Changes.GetChanges(host.WorkspaceRoot));
        Assert.Equal(FileChangeStatus.Rejected, rejected.Status);
        Assert.Contains("keep it for now", rejected.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteFile_WhenApproved_DeletesTheFileAndRollbackRestoresIt()
    {
        using var host = new EditingTestHost();
        var victim = host.WorkspacePath("victim.txt");
        await File.WriteAllTextAsync(victim, "important data\n");
        ToolApprovalRequest? captured = null;

        var result = await host.CallAsync(
            "delete_file",
            new { path = "victim.txt" },
            approval: (request, _) =>
            {
                captured = request;
                return Task.FromResult(ToolApprovalDecision.Allow);
            });

        Assert.True(result.Success, result.Content);
        Assert.NotNull(captured);
        Assert.Equal("delete_file", captured!.ToolName);
        Assert.Equal("Delete file", captured.Operation);
        Assert.Equal("victim.txt", captured.Path);
        Assert.Contains("victim.txt", captured.Details, StringComparison.Ordinal);
        Assert.Contains("15 bytes", captured.Details, StringComparison.Ordinal);
        Assert.False(File.Exists(victim));
        Assert.Contains("Deleted 'victim.txt'", result.Content, StringComparison.Ordinal);
        Assert.Contains("Operation: Delete", result.Content, StringComparison.Ordinal);
        Assert.Contains("Status: Applied", result.Content, StringComparison.Ordinal);

        var change = Assert.Single(host.Changes.GetChanges(host.WorkspaceRoot));
        Assert.Equal(FileChangeOperation.Delete, change.Operation);
        Assert.Equal(FileChangeStatus.Applied, change.Status);
        Assert.Equal(FileHashes.Sha256OfText("important data\n"), change.OriginalSha256);

        var rollback = await host.Changes.RollbackChangeAsync(host.WorkspaceRoot, change.Id);
        Assert.True(rollback.Success, rollback.Message);
        Assert.Equal("important data\n", await File.ReadAllTextAsync(victim));
        Assert.Equal(FileChangeStatus.RolledBack, rollback.Change!.Status);
    }

    [Fact]
    public async Task EditingTools_FirstWriteCreatesOneTaskCheckpointThatLaterWritesReuse()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "# Readme\n");

        var created = await host.CallAsync("create_file", new { path = "a.txt", content = "first\n" }, taskId: "task-42");
        Assert.True(created.Success, created.Content);
        var read = await host.ReadAsync("a.txt", taskId: "task-42");
        Assert.True(read.Success, read.Content);
        var written = await host.CallAsync("write_file", new { path = "a.txt", content = "second\n" }, taskId: "task-42");
        Assert.True(written.Success, written.Content);

        var checkpoint = Assert.Single(host.Checkpoints.GetCheckpoints(host.WorkspaceRoot));
        Assert.Equal("task-42", checkpoint.TaskId);
        Assert.Equal("Before edits of task task-42", checkpoint.Label);
        Assert.Equal(["README.md"], checkpoint.Files.Select(entry => entry.RelativePath).ToArray());

        var changes = host.Changes.GetChanges(host.WorkspaceRoot);
        Assert.Equal(2, changes.Count);
        Assert.All(changes, change => Assert.Equal(checkpoint.Id, change.CheckpointId));
        Assert.Equal(["a.txt", "a.txt"], changes.Select(change => change.RelativePath).ToArray());
        // The journal lists newest changes first.
        Assert.Equal(FileChangeOperation.Write, changes[0].Operation);
        Assert.Equal(FileChangeOperation.Create, changes[1].Operation);
    }

    [Fact]
    public async Task SaveEditor_WithStaleBaseHash_ReportsConflictAndPreservesExternalDiskContent()
    {
        using var host = new EditingTestHost();
        var notes = host.WorkspacePath("notes.txt");
        await File.WriteAllTextAsync(notes, "one\n");

        var opened = await host.Editing.LoadEditorFileAsync(host.WorkspaceRoot, "notes.txt");
        Assert.True(opened.Success, opened.ErrorMessage);
        Assert.True(opened.Exists);
        Assert.Equal("one\n", opened.Content);
        Assert.Equal(FileHashes.Sha256OfText("one\n"), opened.Sha256);

        await File.WriteAllTextAsync(notes, "external edit on disk\n");

        var save = await host.Editing.SaveEditorAsync(host.WorkspaceRoot, "notes.txt", "editor buffer\n", opened.Sha256, taskId: "editor-1");

        Assert.False(save.Success);
        Assert.Equal("conflict", save.ErrorCode);
        Assert.Contains("changed on disk since it was opened", save.ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal("external edit on disk\n", await File.ReadAllTextAsync(notes));
        var conflict = Assert.Single(host.Changes.GetChanges(host.WorkspaceRoot));
        Assert.Equal(FileChangeStatus.Conflict, conflict.Status);
        Assert.Equal(FileChangeOperation.EditorSave, conflict.Operation);
        Assert.Contains("changed on disk", conflict.Error!, StringComparison.Ordinal);
        Assert.Equal("external edit on disk\n", conflict.OriginalContent);

        var reopened = await host.Editing.LoadEditorFileAsync(host.WorkspaceRoot, "notes.txt");
        Assert.True(reopened.Success, reopened.ErrorMessage);
        var saved = await host.Editing.SaveEditorAsync(host.WorkspaceRoot, "notes.txt", "saved from editor\n", reopened.Sha256, taskId: "editor-1");
        Assert.True(saved.Success, saved.ErrorMessage);
        Assert.Equal("saved from editor\n", await File.ReadAllTextAsync(notes));
        Assert.Equal(2, host.Changes.GetChanges(host.WorkspaceRoot).Count);

        var noChange = await host.Editing.SaveEditorAsync(host.WorkspaceRoot, "notes.txt", "saved from editor\n", saved.Sha256, taskId: "editor-1");
        Assert.False(noChange.Success);
        Assert.Equal("no_change", noChange.ErrorCode);
    }

    [Fact]
    public async Task EditorLoadAndSave_WithPathOutsideWorkspace_AreRejectedWithoutTouchingTheFile()
    {
        using var host = new EditingTestHost();
        var outside = Path.Combine(Path.GetDirectoryName(host.WorkspaceRoot)!, "outside.txt");
        await File.WriteAllTextAsync(outside, "outside original\n");
        var outsideHash = FileHashes.Sha256OfText("outside original\n");

        var load = await host.Editing.LoadEditorFileAsync(host.WorkspaceRoot, "../outside.txt");
        Assert.False(load.Success);
        Assert.Equal("access_denied", load.ErrorCode);

        var save = await host.Editing.SaveEditorAsync(host.WorkspaceRoot, "../outside.txt", "hacked\n", outsideHash, taskId: "editor-1");
        Assert.False(save.Success);
        Assert.Equal("access_denied", save.ErrorCode);

        var absoluteSave = await host.Editing.SaveEditorAsync(host.WorkspaceRoot, outside, "hacked\n", outsideHash, taskId: "editor-1");
        Assert.False(absoluteSave.Success);
        Assert.Equal("access_denied", absoluteSave.ErrorCode);

        Assert.Equal("outside original\n", await File.ReadAllTextAsync(outside));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(10_000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }

            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void TryDeleteJunction(string linkPath)
    {
        try
        {
            if (Directory.Exists(linkPath))
            {
                Directory.Delete(linkPath, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; TempDirectory disposal removes the rest.
        }
    }
}
