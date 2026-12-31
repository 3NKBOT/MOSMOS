using MOSMOS.Core.Abstractions;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Tools;

public sealed class CommandPermissionTests
{
    private static ToolPermissionPolicy Policy(
        IReadOnlyList<ToolPermissionRule>? rules = null,
        IReadOnlyList<string>? allowed = null,
        IReadOnlyList<string>? denied = null) => new()
        {
            Rules = rules ?? [],
            AllowedCommands = allowed ?? [],
            DeniedCommands = denied ?? [],
        };

    [Fact]
    public async Task DefaultPolicy_CapturesCommandLineAndRunsOnlyAfterApproval()
    {
        using var workspace = new TempDirectory();
        var runner = new RecordingProcessRunner();
        var registry = new ToolRegistry([new RunCommandTool(runner)], NullLogger<ToolRegistry>.Instance);
        ToolApprovalRequest? captured = null;
        var approvals = 0;

        var result = await registry.DispatchAsync(
            new ToolCall("call-1", "run_command", """{"command":"dotnet","arguments":"--version"}"""),
            Context(workspace.Path, (request, _) =>
            {
                approvals++;
                captured = request;
                return Task.FromResult(ToolApprovalDecision.Allow);
            }));

        Assert.True(result.Success, result.Content);
        Assert.Equal(1, approvals);
        Assert.Single(runner.Requests);
        Assert.NotNull(captured);
        Assert.Equal("dotnet --version", captured!.CommandLine);
        Assert.Equal(workspace.Path, captured.Path);
    }

    [Theory]
    [InlineData("git", "push origin main", "git push*")]
    [InlineData("rm", "-rf build", "rm")]
    [InlineData("dotnet build", "", "dotnet")]
    [InlineData("where where qmake", "", "where")]
    public async Task DeniedCommandPattern_DeniesBeforeApprovalAndNeverRuns(string command, string arguments, string pattern)
    {
        using var workspace = new TempDirectory();
        var runner = new RecordingProcessRunner();
        var registry = new ToolRegistry([new RunCommandTool(runner)], NullLogger<ToolRegistry>.Instance);
        var approvals = 0;
        var argumentsJson = $$"""{"command":"{{command}}","arguments":"{{arguments}}"}""";

        var result = await registry.DispatchAsync(
            new ToolCall("call-1", "run_command", argumentsJson),
            Context(
                workspace.Path,
                (_, _) =>
                {
                    approvals++;
                    return Task.FromResult(ToolApprovalDecision.Allow);
                },
                Policy(denied: [pattern])));

        Assert.False(result.Success);
        Assert.Equal("command_denied", result.ErrorCode);
        Assert.Equal(0, approvals);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task AllowedCommandList_MatchingCommandSkipsApprovalAndRuns()
    {
        using var workspace = new TempDirectory();
        var runner = new RecordingProcessRunner();
        var registry = new ToolRegistry([new RunCommandTool(runner)], NullLogger<ToolRegistry>.Instance);
        var approvals = 0;

        var result = await registry.DispatchAsync(
            new ToolCall("call-1", "run_command", """{"command":"dotnet","arguments":"build -c Debug"}"""),
            Context(
                workspace.Path,
                (_, _) =>
                {
                    approvals++;
                    return Task.FromResult(ToolApprovalDecision.Deny("should not be asked"));
                },
                Policy(allowed: ["dotnet build*"])));

        Assert.True(result.Success, result.Content);
        Assert.Equal(0, approvals);
        var request = Assert.Single(runner.Requests);
        Assert.Equal("dotnet", request.FileName);
        Assert.Equal("build -c Debug", request.Arguments);
    }

    [Fact]
    public async Task AllowedCommandList_MatchesNormalizedExecutableForWholeCommandLine()
    {
        using var workspace = new TempDirectory();
        var runner = new RecordingProcessRunner();
        var registry = new ToolRegistry([new RunCommandTool(runner)], NullLogger<ToolRegistry>.Instance);
        var approvals = 0;

        var result = await registry.DispatchAsync(
            new ToolCall("call-1", "run_command", """{"command":"dotnet build","arguments":"-c Debug"}"""),
            Context(
                workspace.Path,
                (_, _) =>
                {
                    approvals++;
                    return Task.FromResult(ToolApprovalDecision.Deny("should not be asked"));
                },
                Policy(allowed: ["dotnet"])));

        Assert.True(result.Success, result.Content);
        Assert.Equal(0, approvals);
        var request = Assert.Single(runner.Requests);
        Assert.Equal("dotnet", request.FileName);
        Assert.Equal("build -c Debug", request.Arguments);
    }

    [Fact]
    public async Task AllowedCommandList_NonMatchingCommandIsDeniedWithoutApprovalOrExecution()
    {
        using var workspace = new TempDirectory();
        var runner = new RecordingProcessRunner();
        var registry = new ToolRegistry([new RunCommandTool(runner)], NullLogger<ToolRegistry>.Instance);
        var approvals = 0;

        var result = await registry.DispatchAsync(
            new ToolCall("call-1", "run_command", """{"command":"dotnet","arguments":"build"}"""),
            Context(
                workspace.Path,
                (_, _) =>
                {
                    approvals++;
                    return Task.FromResult(ToolApprovalDecision.Allow);
                },
                Policy(allowed: ["dotnet test*"])));

        Assert.False(result.Success);
        Assert.Equal("command_not_allowed", result.ErrorCode);
        Assert.Equal(0, approvals);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task AllowRule_CannotBypassDeniedCommandsList()
    {
        using var workspace = new TempDirectory();
        var runner = new RecordingProcessRunner();
        var registry = new ToolRegistry([new RunCommandTool(runner)], NullLogger<ToolRegistry>.Instance);

        var result = await registry.DispatchAsync(
            new ToolCall("call-1", "run_command", """{"command":"git","arguments":"push origin main"}"""),
            Context(
                workspace.Path,
                approval: null,
                policy: Policy(
                    rules: [new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "run_command" }],
                    denied: ["git push*"])));

        Assert.False(result.Success);
        Assert.Equal("command_denied", result.ErrorCode);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task AskRule_OverridesAllowedCommandsAndStillRequiresApproval()
    {
        using var workspace = new TempDirectory();
        var runner = new RecordingProcessRunner();
        var registry = new ToolRegistry([new RunCommandTool(runner)], NullLogger<ToolRegistry>.Instance);
        var policy = Policy(
            rules: [new ToolPermissionRule { Action = ToolPermissionAction.Ask, Tool = "run_command" }],
            allowed: ["dotnet *"]);
        var approvals = 0;

        var denied = await registry.DispatchAsync(
            new ToolCall("call-1", "run_command", """{"command":"dotnet","arguments":"build"}"""),
            Context(
                workspace.Path,
                (_, _) =>
                {
                    approvals++;
                    return Task.FromResult(ToolApprovalDecision.Deny("no build"));
                },
                policy));
        var approved = await registry.DispatchAsync(
            new ToolCall("call-2", "run_command", """{"command":"dotnet","arguments":"build"}"""),
            Context(
                workspace.Path,
                (_, _) =>
                {
                    approvals++;
                    return Task.FromResult(ToolApprovalDecision.Allow);
                },
                policy));

        Assert.Equal("approval_denied", denied.ErrorCode);
        Assert.True(approved.Success, approved.Content);
        Assert.Equal(2, approvals);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task RunCommand_WhenPolicyDeniesUntrustedOrReadOnly_NeverApprovesOrRuns()
    {
        using var workspace = new TempDirectory();
        var runner = new RecordingProcessRunner();
        var registry = new ToolRegistry([new RunCommandTool(runner)], NullLogger<ToolRegistry>.Instance);
        var approvals = 0;

        var readOnly = await registry.DispatchAsync(
            new ToolCall("call-1", "run_command", """{"command":"dotnet","arguments":"build"}"""),
            Context(
                workspace.Path,
                (_, _) =>
                {
                    approvals++;
                    return Task.FromResult(ToolApprovalDecision.Allow);
                },
                Policy() with { ReadOnly = true }));
        var untrusted = await registry.DispatchAsync(
            new ToolCall("call-2", "run_command", """{"command":"dotnet","arguments":"build"}"""),
            Context(
                workspace.Path,
                (_, _) =>
                {
                    approvals++;
                    return Task.FromResult(ToolApprovalDecision.Allow);
                },
                Policy() with { RequireTrustedWorkspace = true, WorkspaceTrusted = false }));

        Assert.Equal("read_only_restricted", readOnly.ErrorCode);
        Assert.Equal("workspace_untrusted", untrusted.ErrorCode);
        Assert.Equal(0, approvals);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task TargetArgument_IsEvaluatedAgainstPerPathRules()
    {
        using var workspace = new TempDirectory();
        var tool = new StubTool("build_project");
        var registry = new ToolRegistry([tool], NullLogger<ToolRegistry>.Instance);
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "build_project", PathPattern = "blocked/**" },
        ]);

        var denied = await registry.DispatchAsync(
            new ToolCall("call-1", "build_project", """{"target":"blocked/App.sln"}"""),
            Context(workspace.Path, approval: null, policy));
        var allowed = await registry.DispatchAsync(
            new ToolCall("call-2", "build_project", """{"target":"src/App.sln"}"""),
            Context(workspace.Path, approval: null, policy));

        Assert.False(denied.Success);
        Assert.Equal("permission_rule_denied", denied.ErrorCode);
        Assert.True(allowed.Success, allowed.Content);
        Assert.Equal(1, tool.Executions);
    }

    [Fact]
    public async Task WorkingDirectoryArgument_IsEvaluatedAgainstPerPathRules()
    {
        using var workspace = new TempDirectory();
        var runner = new RecordingProcessRunner();
        var registry = new ToolRegistry([new RunCommandTool(runner)], NullLogger<ToolRegistry>.Instance);
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "run_command", PathPattern = "sub/**" },
        ]);
        var approvals = 0;

        var denied = await registry.DispatchAsync(
            new ToolCall("call-1", "run_command", """{"command":"dotnet","arguments":"build","working_directory":"sub/nested"}"""),
            Context(
                workspace.Path,
                (_, _) =>
                {
                    approvals++;
                    return Task.FromResult(ToolApprovalDecision.Allow);
                },
                policy));

        Assert.False(denied.Success);
        Assert.Equal("permission_rule_denied", denied.ErrorCode);
        Assert.Equal(0, approvals);
        Assert.Empty(runner.Requests);
    }

    private static ToolExecutionContext Context(
        string workspace,
        Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>>? approval,
        ToolPermissionPolicy? policy = null) => new()
        {
            WorkspaceRoot = workspace,
            TaskId = "task-1",
            ApprovalHandler = approval,
            PermissionPolicy = policy ?? ToolPermissionPolicy.Default,
        };

    private sealed class StubTool(string name) : ITool
    {
        public int Executions { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = name,
            Description = name,
            ParametersSchemaJson = """{"type":"object","properties":{"target":{"type":"string"}}}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
        {
            Executions++;
            return Task.FromResult(ToolResult.Ok("ok"));
        }
    }

    private sealed class RecordingProcessRunner : IProcessRunner
    {
        public List<ProcessExecutionRequest> Requests { get; } = [];

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ProcessExecutionResult
            {
                ExitCode = 0,
                StandardOutput = "ok\n",
                Elapsed = TimeSpan.FromSeconds(0.1),
            });
        }
    }
}
