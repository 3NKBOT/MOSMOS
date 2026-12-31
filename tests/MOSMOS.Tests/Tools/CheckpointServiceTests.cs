using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Checkpoints;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Tools;

public sealed class CheckpointServiceTests
{
    [Fact]
    public async Task CreateCheckpointAsync_InGitRepository_RecordsGitMetadataFilesAndNote()
    {
        var git = FakeGitCommandRunner.GitRepository();
        using var host = new EditingTestHost(gitCommandRunner: git);
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "# Demo\n");
        Directory.CreateDirectory(Path.Combine(host.WorkspaceRoot, "src"));
        await File.WriteAllTextAsync(host.WorkspacePath("src/App.cs"), "class App {}\n");
        WorkspaceCheckpoint? notified = null;
        host.Checkpoints.CheckpointCreated += (_, checkpoint) => notified = checkpoint;

        var checkpoint = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "task-1");

        Assert.Equal(CheckpointKind.Git, checkpoint.Kind);
        Assert.Equal("Before edits of task task-1", checkpoint.Label);
        Assert.Equal("task-1", checkpoint.TaskId);
        Assert.Equal("main", checkpoint.GitBranch);
        Assert.Equal("1111111111111111111111111111111111111111", checkpoint.GitHead);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", checkpoint.GitSnapshotObject);
        Assert.Contains("Git-aware checkpoint", checkpoint.Note, StringComparison.Ordinal);
        Assert.False(checkpoint.Truncated);
        Assert.Empty(checkpoint.SkippedPaths);

        Assert.Equal(2, checkpoint.Files.Count);
        var readme = Assert.Single(checkpoint.Files, entry => entry.RelativePath == "README.md");
        Assert.Equal(FileHashes.Sha256OfText("# Demo\n"), readme.Sha256);
        Assert.Equal(7, readme.SizeBytes);
        var app = Assert.Single(checkpoint.Files, entry => entry.RelativePath == "src/App.cs");
        Assert.Equal(FileHashes.Sha256OfText("class App {}\n"), app.Sha256);

        Assert.Contains(git.Calls, call => call.SequenceEqual(["rev-parse", "--is-inside-work-tree"]));
        Assert.Contains(git.Calls, call => call.SequenceEqual(["symbolic-ref", "--short", "-q", "HEAD"]));
        Assert.Contains(git.Calls, call => call.SequenceEqual(["rev-parse", "HEAD"]));
        Assert.Contains(git.Calls, call => call.SequenceEqual(["status", "--porcelain"]));
        Assert.Contains(git.Calls, call => call.SequenceEqual(["stash", "create", "MOSMOS checkpoint: Before edits of task task-1"]));

        Assert.NotNull(notified);
        Assert.Equal(checkpoint.Id, notified!.Id);
        Assert.Equal(checkpoint.Id, Assert.Single(host.Checkpoints.GetCheckpoints(host.WorkspaceRoot)).Id);
        Assert.Equal(checkpoint.Id, (await host.Checkpoints.GetCheckpointAsync(host.WorkspaceRoot, checkpoint.Id))!.Id);
    }

    [Fact]
    public async Task CreateCheckpointAsync_WhenGitUnavailable_UsesLocalBackupWithoutCallingGit()
    {
        var git = new FakeGitCommandRunner(false, _ => throw new InvalidOperationException("git must not run when unavailable"));
        using var host = new EditingTestHost(gitCommandRunner: git);
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "# Demo\n");
        WorkspaceCheckpoint? notified = null;
        host.Checkpoints.CheckpointCreated += (_, checkpoint) => notified = checkpoint;

        var checkpoint = await host.Checkpoints.CreateCheckpointAsync(host.WorkspaceRoot, "Manual snapshot", taskId: null);

        Assert.Equal(CheckpointKind.LocalBackup, checkpoint.Kind);
        Assert.Equal("Manual snapshot", checkpoint.Label);
        Assert.Null(checkpoint.TaskId);
        Assert.Null(checkpoint.GitHead);
        Assert.Null(checkpoint.GitBranch);
        Assert.Null(checkpoint.GitSnapshotObject);
        Assert.Contains("local backup", checkpoint.Note, StringComparison.OrdinalIgnoreCase);
        Assert.Single(checkpoint.Files);
        Assert.Empty(git.Calls);
        Assert.Same(checkpoint, notified);
    }

    [Fact]
    public async Task CreateCheckpointAsync_WhenWorkspaceIsNotARepository_UsesLocalBackupWithoutStash()
    {
        var git = new FakeGitCommandRunner(true, args =>
            args.SequenceEqual(["rev-parse", "--is-inside-work-tree"])
                ? new GitCommandResult(128, string.Empty, "fatal: not a git repository")
                : throw new InvalidOperationException("Only the repository probe may run outside a repository."));
        using var host = new EditingTestHost(gitCommandRunner: git);
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "# Demo\n");

        var checkpoint = await host.Checkpoints.CreateCheckpointAsync(host.WorkspaceRoot, "Before edits", "task-9");

        Assert.Equal(CheckpointKind.LocalBackup, checkpoint.Kind);
        Assert.Equal("task-9", checkpoint.TaskId);
        Assert.Null(checkpoint.GitBranch);
        Assert.Null(checkpoint.GitHead);
        Assert.Null(checkpoint.GitSnapshotObject);
        Assert.Contains("Git repository was not available", checkpoint.Note, StringComparison.Ordinal);
        var call = Assert.Single(git.Calls);
        Assert.Equal(["rev-parse", "--is-inside-work-tree"], call.ToArray());
    }

    [Fact]
    public async Task CreateCheckpointAsync_WhenGitSnapshotFails_KeepsGitKindWithoutSnapshotObject()
    {
        var git = FakeGitCommandRunner.GitRepository(stashObject: null);
        using var host = new EditingTestHost(gitCommandRunner: git);
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "# Demo\n");

        var checkpoint = await host.Checkpoints.CreateCheckpointAsync(host.WorkspaceRoot, "Before edits", "task-1");

        Assert.Equal(CheckpointKind.Git, checkpoint.Kind);
        Assert.Equal("main", checkpoint.GitBranch);
        Assert.NotNull(checkpoint.GitHead);
        Assert.Null(checkpoint.GitSnapshotObject);
        Assert.Contains("Git-aware checkpoint", checkpoint.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateCheckpointAsync_OversizedFile_IsMarkedTruncatedAndListedAsSkipped()
    {
        using var host = new EditingTestHost(gitCommandRunner: FakeGitCommandRunner.GitRepository());
        await File.WriteAllTextAsync(host.WorkspacePath("small.txt"), "hello");
        await File.WriteAllBytesAsync(
            host.WorkspacePath("large.bin"),
            new byte[WorkspaceCheckpointService.MaximumFileBytes + 1]);

        var checkpoint = await host.Checkpoints.CreateCheckpointAsync(host.WorkspaceRoot, "Before edits", "task-1");

        Assert.True(checkpoint.Truncated);
        Assert.Equal(["large.bin"], checkpoint.SkippedPaths.ToArray());
        Assert.Equal("small.txt", Assert.Single(checkpoint.Files).RelativePath);
    }

    [Fact]
    public async Task EnsureCheckpointAsync_ReusesTheExistingCheckpointForTheSameTask()
    {
        using var host = new EditingTestHost(gitCommandRunner: FakeGitCommandRunner.GitRepository());
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "# Demo\n");

        var first = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "task-1");
        var repeated = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "task-1");
        var otherTask = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "task-2");

        Assert.Equal(first.Id, repeated.Id);
        Assert.NotEqual(first.Id, otherTask.Id);
        Assert.Equal(2, host.Checkpoints.GetCheckpoints(host.WorkspaceRoot).Count);
        Assert.Single(host.Checkpoints.GetCheckpoints(host.WorkspaceRoot), checkpoint => checkpoint.TaskId == "task-1");

        // Without a task id there is nothing to key on, so each call takes its own labelled manual checkpoint.
        var manualFirst = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, null);
        var manualSecond = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "  ");
        Assert.Equal("Before manual edit", manualFirst.Label);
        Assert.Null(manualFirst.TaskId);
        Assert.NotEqual(manualFirst.Id, manualSecond.Id);
        Assert.Equal(4, host.Checkpoints.GetCheckpoints(host.WorkspaceRoot).Count);
    }

    [Fact]
    public async Task RestoreCheckpointAsync_RestoresModifiedAndDeletedFilesRemovesCreatedFilesAndKeepsUnrelatedUserWork()
    {
        using var host = new EditingTestHost(gitCommandRunner: FakeGitCommandRunner.GitRepository());
        await File.WriteAllTextAsync(host.WorkspacePath("existing.txt"), "original content\n");
        await File.WriteAllTextAsync(host.WorkspacePath("victim.txt"), "delete me\n");
        await File.WriteAllTextAsync(host.WorkspacePath("user-notes.txt"), "user notes v1\n");

        var checkpoint = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "task-restore");
        Assert.Equal(3, checkpoint.Files.Count);

        var edit = await host.Editing.WriteFileAsync(
            host.WorkspaceRoot, "existing.txt", "agent changed content\n",
            expectedSha256: FileHashes.Sha256OfText("original content\n"), taskId: "task-restore");
        Assert.True(edit.Success, edit.ErrorMessage);
        var create = await host.Editing.CreateFileAsync(host.WorkspaceRoot, "created/new.txt", "created by agent\n", "task-restore");
        Assert.True(create.Success, create.ErrorMessage);
        var delete = await host.Editing.DeleteFileAsync(host.WorkspaceRoot, "victim.txt", "task-restore");
        Assert.True(delete.Success, delete.ErrorMessage);

        // User work that MOSMOS never touched: an edited pre-existing file and a brand-new file.
        await File.WriteAllTextAsync(host.WorkspacePath("user-notes.txt"), "user notes v2\n");
        await File.WriteAllTextAsync(host.WorkspacePath("user-created.txt"), "user created\n");

        var restore = await host.Checkpoints.RestoreCheckpointAsync(host.WorkspaceRoot, checkpoint.Id);

        Assert.True(restore.Success, restore.Message);
        Assert.Empty(restore.Conflicts);
        Assert.Equal(["existing.txt", "victim.txt"], restore.RestoredFiles.ToArray());
        Assert.Equal(["created/new.txt"], restore.DeletedFiles.ToArray());
        Assert.Contains("Checkpoint restored:", restore.Message, StringComparison.Ordinal);
        Assert.Contains("restored 2 file(s)", restore.Message, StringComparison.Ordinal);
        Assert.Contains("removed 1 file(s) created after the checkpoint", restore.Message, StringComparison.Ordinal);

        Assert.Equal("original content\n", await File.ReadAllTextAsync(host.WorkspacePath("existing.txt")));
        Assert.Equal("delete me\n", await File.ReadAllTextAsync(host.WorkspacePath("victim.txt")));
        Assert.False(File.Exists(host.WorkspacePath("created/new.txt")));
        Assert.Equal("user notes v2\n", await File.ReadAllTextAsync(host.WorkspacePath("user-notes.txt")));
        Assert.Equal("user created\n", await File.ReadAllTextAsync(host.WorkspacePath("user-created.txt")));

        var changes = host.Changes.GetChanges(host.WorkspaceRoot);
        Assert.Equal(3, changes.Count);
        Assert.All(changes, change => Assert.Equal(FileChangeStatus.RolledBack, change.Status));
    }

    [Fact]
    public async Task RestoreCheckpointAsync_WhenUserEditedFileAfterAgentWrite_ReportsConflictAndKeepsUserContent()
    {
        using var host = new EditingTestHost(gitCommandRunner: FakeGitCommandRunner.GitRepository());
        await File.WriteAllTextAsync(host.WorkspacePath("notes.txt"), "original\n");
        var checkpoint = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "task-conflict");

        var edit = await host.Editing.WriteFileAsync(
            host.WorkspaceRoot, "notes.txt", "agent edit\n",
            expectedSha256: FileHashes.Sha256OfText("original\n"), taskId: "task-conflict");
        Assert.True(edit.Success, edit.ErrorMessage);
        await File.WriteAllTextAsync(host.WorkspacePath("notes.txt"), "user external edit\n");

        var restore = await host.Checkpoints.RestoreCheckpointAsync(host.WorkspaceRoot, checkpoint.Id);

        Assert.False(restore.Success);
        Assert.StartsWith("Checkpoint restore incomplete:", restore.Message, StringComparison.Ordinal);
        var conflict = Assert.Single(restore.Conflicts);
        Assert.Contains("notes.txt", conflict, StringComparison.Ordinal);
        Assert.Contains("changed on disk outside MOSMOS", conflict, StringComparison.Ordinal);
        Assert.Empty(restore.RestoredFiles);
        Assert.Empty(restore.DeletedFiles);
        Assert.Equal("user external edit\n", await File.ReadAllTextAsync(host.WorkspacePath("notes.txt")));
        Assert.Equal(FileChangeStatus.Applied, Assert.Single(host.Changes.GetChanges(host.WorkspaceRoot)).Status);
    }

    [Fact]
    public async Task RestoreCheckpointAsync_WithUnsavedEditorBuffer_ReportsConflictAndLeavesFileUntouched()
    {
        using var host = new EditingTestHost(gitCommandRunner: FakeGitCommandRunner.GitRepository());
        await File.WriteAllTextAsync(host.WorkspacePath("notes.txt"), "original\n");
        var checkpoint = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "task-buffer");

        var edit = await host.Editing.WriteFileAsync(
            host.WorkspaceRoot, "notes.txt", "agent edit\n",
            expectedSha256: FileHashes.Sha256OfText("original\n"), taskId: "task-buffer");
        Assert.True(edit.Success, edit.ErrorMessage);
        var fullPath = host.WorkspacePath("notes.txt");
        host.UnsavedBuffers.Set(host.WorkspaceRoot, fullPath, "unsaved draft\n");

        var restore = await host.Checkpoints.RestoreCheckpointAsync(host.WorkspaceRoot, checkpoint.Id);

        Assert.False(restore.Success);
        var conflict = Assert.Single(restore.Conflicts);
        Assert.Contains("notes.txt", conflict, StringComparison.Ordinal);
        Assert.Contains("unsaved editor changes", conflict, StringComparison.Ordinal);
        Assert.Empty(restore.RestoredFiles);
        Assert.Empty(restore.DeletedFiles);
        Assert.Equal("agent edit\n", await File.ReadAllTextAsync(fullPath));
        Assert.Equal(FileChangeStatus.Applied, Assert.Single(host.Changes.GetChanges(host.WorkspaceRoot)).Status);
    }

    [Fact]
    public async Task RestoreCheckpointAsync_WithoutMosmosChanges_ReturnsSuccessAndLeavesUserFilesAlone()
    {
        using var host = new EditingTestHost(gitCommandRunner: FakeGitCommandRunner.GitRepository());
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "# Original\n");
        var checkpoint = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "task-idle");

        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "# Edited directly by the user\n");
        await File.WriteAllTextAsync(host.WorkspacePath("new-user-file.txt"), "untouched\n");

        var restore = await host.Checkpoints.RestoreCheckpointAsync(host.WorkspaceRoot, checkpoint.Id);

        Assert.True(restore.Success, restore.Message);
        Assert.Contains("already matches this checkpoint", restore.Message, StringComparison.Ordinal);
        Assert.Empty(restore.RestoredFiles);
        Assert.Empty(restore.DeletedFiles);
        Assert.Empty(restore.Conflicts);
        Assert.Equal("# Edited directly by the user\n", await File.ReadAllTextAsync(host.WorkspacePath("README.md")));
        Assert.Equal("untouched\n", await File.ReadAllTextAsync(host.WorkspacePath("new-user-file.txt")));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));

        var missing = await host.Checkpoints.RestoreCheckpointAsync(host.WorkspaceRoot, "missing-checkpoint-id");
        Assert.False(missing.Success);
        Assert.Contains("was not found", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Checkpoints_ArePersistedAndRestorableFromAFreshServiceInstance()
    {
        var git = FakeGitCommandRunner.GitRepository();
        using var host = new EditingTestHost(gitCommandRunner: git);
        await File.WriteAllTextAsync(host.WorkspacePath("notes.txt"), "original\n");
        var created = await host.Checkpoints.EnsureCheckpointAsync(host.WorkspaceRoot, "task-persist");

        var edit = await host.Editing.WriteFileAsync(
            host.WorkspaceRoot, "notes.txt", "changed by agent\n",
            expectedSha256: FileHashes.Sha256OfText("original\n"), taskId: "task-persist");
        Assert.True(edit.Success, edit.ErrorMessage);

        var fresh = new WorkspaceCheckpointService(
            host.Paths,
            host.Changes,
            new GitWorkspaceService(git, NullLogger<GitWorkspaceService>.Instance),
            NullLogger<WorkspaceCheckpointService>.Instance,
            host.UnsavedBuffers);

        var loaded = Assert.Single(await fresh.LoadCheckpointsAsync(host.WorkspaceRoot));
        Assert.Equal(created.Id, loaded.Id);
        Assert.Equal(created.Label, loaded.Label);
        Assert.Equal(created.TaskId, loaded.TaskId);
        Assert.Equal(CheckpointKind.Git, loaded.Kind);
        Assert.Equal(created.GitBranch, loaded.GitBranch);
        Assert.Equal(created.GitHead, loaded.GitHead);
        Assert.Equal(created.GitSnapshotObject, loaded.GitSnapshotObject);
        Assert.Equal(
            created.Files.Select(entry => entry.RelativePath).ToArray(),
            loaded.Files.Select(entry => entry.RelativePath).ToArray());
        Assert.Equal(created.Files[0].Sha256, loaded.Files[0].Sha256);
        Assert.Equal(loaded.Id, (await fresh.GetCheckpointAsync(host.WorkspaceRoot, loaded.Id))!.Id);

        var restore = await fresh.RestoreCheckpointAsync(host.WorkspaceRoot, loaded.Id);

        Assert.True(restore.Success, restore.Message);
        Assert.Equal(["notes.txt"], restore.RestoredFiles.ToArray());
        Assert.Equal("original\n", await File.ReadAllTextAsync(host.WorkspacePath("notes.txt")));
    }
}
