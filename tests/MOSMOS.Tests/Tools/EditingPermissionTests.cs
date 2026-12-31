using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Tests.Tools;

public sealed class EditingPermissionTests
{
    private static ToolPermissionPolicy Policy(
        IReadOnlyList<ToolPermissionRule>? rules = null,
        IReadOnlyList<string>? protectedPaths = null,
        bool readOnly = false,
        bool requireTrust = false,
        bool trusted = true) => new()
        {
            Rules = rules ?? [],
            ProtectedPaths = protectedPaths ?? AppSettingsDefaults.CreateDefaultProtectedPaths(),
            ReadOnly = readOnly,
            RequireTrustedWorkspace = requireTrust,
            WorkspaceTrusted = trusted,
        };

    [Fact]
    public async Task ProtectedPaths_DenyCreatingEditingAndDeletingGitAndMosmosFilesButAllowReads()
    {
        using var host = new EditingTestHost();
        Directory.CreateDirectory(host.WorkspacePath(".git"));
        Directory.CreateDirectory(host.WorkspacePath(".mosmos"));
        await File.WriteAllTextAsync(host.WorkspacePath(".git/HEAD"), "ref: refs/heads/main\n");
        await File.WriteAllTextAsync(host.WorkspacePath(".mosmos/state.json"), "{}\n");
        var approvals = 0;

        var readGit = await host.CallAsync("read_file", new { path = ".git/HEAD" }, policy: ToolPermissionPolicy.Default);
        var create = await host.CallAsync(
            "create_file",
            new { path = ".git/config", content = "malicious\n" },
            policy: ToolPermissionPolicy.Default);
        var write = await host.CallAsync(
            "write_file",
            new { path = ".mosmos/state.json", content = "changed\n", expected_sha256 = FileHashes.Sha256OfText("{}\n") },
            policy: ToolPermissionPolicy.Default);
        var delete = await host.CallAsync(
            "delete_file",
            new { path = ".git/HEAD" },
            approval: (_, _) =>
            {
                approvals++;
                return Task.FromResult(ToolApprovalDecision.Allow);
            },
            policy: ToolPermissionPolicy.Default);

        Assert.True(readGit.Success, readGit.Content);
        Assert.Equal("protected_path", create.ErrorCode);
        Assert.Equal("protected_path", write.ErrorCode);
        Assert.Equal("protected_path", delete.ErrorCode);
        Assert.Equal(0, approvals);
        Assert.False(File.Exists(host.WorkspacePath(".git/config")));
        Assert.Equal("ref: refs/heads/main\n", await File.ReadAllTextAsync(host.WorkspacePath(".git/HEAD")));
        Assert.Equal("{}\n", await File.ReadAllTextAsync(host.WorkspacePath(".mosmos/state.json")));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
    }

    [Fact]
    public async Task ProtectedPath_DenyCannotBeBypassedByAnAllowRuleOrApprovalHandler()
    {
        using var host = new EditingTestHost();
        Directory.CreateDirectory(host.WorkspacePath(".git"));
        var config = host.WorkspacePath(".git/config");
        await File.WriteAllTextAsync(config, "[core]\n");
        var approvals = 0;
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "delete_file", PathPattern = ".git/**" },
        ]);

        var result = await host.CallAsync(
            "delete_file",
            new { path = ".git/config" },
            approval: (_, _) =>
            {
                approvals++;
                return Task.FromResult(ToolApprovalDecision.Allow);
            },
            policy: policy);

        Assert.False(result.Success);
        Assert.Equal("protected_path", result.ErrorCode);
        Assert.Equal(0, approvals);
        Assert.Equal("[core]\n", await File.ReadAllTextAsync(config));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
    }

    [Fact]
    public async Task CustomProtectedPath_DeniesMatchingMutationButAllowsOtherFiles()
    {
        using var host = new EditingTestHost();
        var policy = Policy(protectedPaths: ["secrets/**"]);

        var secret = await host.CallAsync("create_file", new { path = "secrets/api.txt", content = "token" }, policy: policy);
        var normal = await host.CallAsync("create_file", new { path = "src/api.txt", content = "code\n" }, policy: policy);

        Assert.Equal("protected_path", secret.ErrorCode);
        Assert.False(File.Exists(host.WorkspacePath("secrets/api.txt")));
        Assert.True(normal.Success, normal.Content);
        Assert.True(File.Exists(host.WorkspacePath("src/api.txt")));
    }

    [Fact]
    public async Task PerPathDenyRule_BlocksNormalizedPathAndAllowsOtherPaths()
    {
        using var host = new EditingTestHost();
        Directory.CreateDirectory(host.WorkspacePath("src"));
        var source = host.WorkspacePath("src/app.cs");
        await File.WriteAllTextAsync(source, "class App { }\n");
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "edit_file", PathPattern = "src/**" },
        ]);

        var denied = await host.CallAsync(
            "edit_file",
            new { path = @"src\app.cs", old_text = "App", new_text = "Hacked", expected_sha256 = FileHashes.Sha256OfText("class App { }\n") },
            policy: policy);
        var create = await host.CallAsync("create_file", new { path = "docs/readme.md", content = "docs\n" }, policy: policy);
        var write = await host.CallAsync("create_file", new { path = "src/other.cs", content = "class Other { }\n" }, policy: policy);

        Assert.Equal("permission_rule_denied", denied.ErrorCode);
        Assert.Equal("class App { }\n", await File.ReadAllTextAsync(source));
        Assert.True(create.Success, create.Content);
        Assert.True(write.Success, write.Content);
    }

    [Fact]
    public async Task AskRule_RequiresGenericApprovalAndPassesRequestDetails()
    {
        using var host = new EditingTestHost();
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Ask, Tool = "create_file", PathPattern = "notes/**" },
        ]);

        var withoutHandler = await host.CallAsync("create_file", new { path = "notes/plan.txt", content = "plan\n" }, policy: policy);
        Assert.False(withoutHandler.Success);
        Assert.Equal("approval_denied", withoutHandler.ErrorCode);
        Assert.Contains("No approval handler", withoutHandler.ErrorMessage!, StringComparison.Ordinal);
        Assert.False(File.Exists(host.WorkspacePath("notes/plan.txt")));

        ToolApprovalRequest? captured = null;
        var approved = await host.CallAsync(
            "create_file",
            new { path = "notes/plan.txt", content = "plan\n" },
            approval: (request, _) =>
            {
                captured = request;
                return Task.FromResult(ToolApprovalDecision.Allow);
            },
            policy: policy);

        Assert.True(approved.Success, approved.Content);
        Assert.True(File.Exists(host.WorkspacePath("notes/plan.txt")));
        Assert.NotNull(captured);
        Assert.Equal("create_file", captured!.ToolName);
        Assert.Equal("Create file", captured.Operation);
        Assert.Equal("notes/plan.txt", captured.Path);
        Assert.Contains("notes/plan.txt", captured.Details, StringComparison.Ordinal);
        Assert.Equal(string.Empty, captured.CommandLine);

        var declined = await host.CallAsync(
            "create_file",
            new { path = "notes/second.txt", content = "second\n" },
            approval: (_, _) => Task.FromResult(ToolApprovalDecision.Deny("not now")),
            policy: policy);
        Assert.False(declined.Success);
        Assert.Equal("approval_denied", declined.ErrorCode);
        Assert.Contains("not now", declined.ErrorMessage!, StringComparison.Ordinal);
        Assert.False(File.Exists(host.WorkspacePath("notes/second.txt")));
    }

    [Fact]
    public async Task AllowRule_ForDelete_SkipsApprovalHandler()
    {
        using var host = new EditingTestHost();
        Directory.CreateDirectory(host.WorkspacePath("temp"));
        var victim = host.WorkspacePath("temp/old.txt");
        await File.WriteAllTextAsync(victim, "old\n");
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "delete_file", PathPattern = "temp/**" },
        ]);
        var approvals = 0;

        var result = await host.CallAsync(
            "delete_file",
            new { path = "temp/old.txt" },
            approval: (_, _) =>
            {
                approvals++;
                return Task.FromResult(ToolApprovalDecision.Deny("should not be asked"));
            },
            policy: policy);

        Assert.True(result.Success, result.Content);
        Assert.False(File.Exists(victim));
        Assert.Equal(0, approvals);
    }

    [Fact]
    public async Task ReadOnlyPolicy_DeniesEditsEvenWhenApprovalWouldAllow()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "read me\n");
        var policy = Policy(readOnly: true);
        var approvals = 0;

        var denied = await host.CallAsync(
            "create_file",
            new { path = "new.txt", content = "nope\n" },
            approval: (_, _) =>
            {
                approvals++;
                return Task.FromResult(ToolApprovalDecision.Allow);
            },
            policy: policy);
        var deleteDenied = await host.CallAsync(
            "delete_file",
            new { path = "README.md" },
            approval: (_, _) =>
            {
                approvals++;
                return Task.FromResult(ToolApprovalDecision.Allow);
            },
            policy: policy);
        var read = await host.CallAsync("read_file", new { path = "README.md" }, policy: policy);

        Assert.Equal("read_only_restricted", denied.ErrorCode);
        Assert.Equal("read_only_restricted", deleteDenied.ErrorCode);
        Assert.Equal(0, approvals);
        Assert.False(File.Exists(host.WorkspacePath("new.txt")));
        Assert.Equal("read me\n", await File.ReadAllTextAsync(host.WorkspacePath("README.md")));
        Assert.True(read.Success, read.Content);
    }

    [Fact]
    public async Task UntrustedWorkspacePolicy_DeniesEditsButAllowsReadOnlyInspection()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "read me\n");
        var policy = Policy(requireTrust: true, trusted: false);
        var approvals = 0;

        var denied = await host.CallAsync(
            "create_file",
            new { path = "new.txt", content = "nope\n" },
            approval: (_, _) =>
            {
                approvals++;
                return Task.FromResult(ToolApprovalDecision.Allow);
            },
            policy: policy);
        var read = await host.CallAsync("read_file", new { path = "README.md" }, policy: policy);

        Assert.Equal("workspace_untrusted", denied.ErrorCode);
        Assert.Contains("not trusted", denied.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, approvals);
        Assert.False(File.Exists(host.WorkspacePath("new.txt")));
        Assert.True(read.Success, read.Content);
    }
}
