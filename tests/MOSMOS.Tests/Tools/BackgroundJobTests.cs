using System.Text;
using System.Text.Json;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Execution;

namespace MOSMOS.Tests.Tools;

public sealed class BackgroundJobTests
{
    [Fact]
    public async Task JobStart_RequiresApprovalAndDeniesWhenMissingOrDeclined()
    {
        using var temp = new TempDirectory();
        using var manager = new BackgroundJobManager();
        var tool = new JobStartTool(manager);
        var (command, arguments) = EchoCommand("hello-job");

        var withoutHandler = await ExecuteAsync(tool, new { command, arguments }, Context(temp.Path));
        Assert.False(withoutHandler.Success);
        Assert.Equal("approval_denied", withoutHandler.ErrorCode);

        var declined = await ExecuteAsync(
            tool,
            new { command, arguments },
            Context(temp.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Deny("not now"))));
        Assert.False(declined.Success);
        Assert.Equal("approval_denied", declined.ErrorCode);
        Assert.Contains("not now", declined.Content, StringComparison.Ordinal);
        Assert.Empty(manager.ActiveJobIds);
    }

    [Fact]
    public async Task JobStart_OutputAndStop_RunAnEndToEndJob()
    {
        using var temp = new TempDirectory();
        using var manager = new BackgroundJobManager();
        var start = new JobStartTool(manager);
        var output = new JobOutputTool(manager);
        var stop = new JobStopTool(manager);
        var (command, arguments) = EchoCommand("hello-job");

        var started = await ExecuteAsync(
            start,
            new { command, arguments, label = "echo-job" },
            Context(temp.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow)));
        Assert.True(started.Success, started.Content);
        var jobId = manager.ActiveJobIds.Single();
        Assert.Contains($"Started background job {jobId}", started.Content, StringComparison.Ordinal);
        Assert.Contains($"Use job_output with job_id \"{jobId}\"", started.Content, StringComparison.Ordinal);

        var combined = new StringBuilder();
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var read = await ExecuteAsync(output, new { job_id = jobId, wait_seconds = 2 }, Context(temp.Path));
            Assert.True(read.Success, read.Content);
            combined.AppendLine(read.Content);
            if (read.Content.Contains("exited with code 0", StringComparison.Ordinal))
            {
                break;
            }
        }

        var content = combined.ToString();
        Assert.Contains("hello-job", content, StringComparison.Ordinal);
        Assert.Contains("label: echo-job", content, StringComparison.Ordinal);
        Assert.Contains("exited with code 0", content, StringComparison.Ordinal);

        var stopped = await ExecuteAsync(stop, new { job_id = jobId }, Context(temp.Path));
        Assert.True(stopped.Success, stopped.Content);
        Assert.Contains("is no longer running", stopped.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JobStart_PolicyAllowSkipsTheApprovalPrompt()
    {
        using var temp = new TempDirectory();
        using var manager = new BackgroundJobManager();
        var tool = new JobStartTool(manager);
        var (command, arguments) = EchoCommand("auto-approved");
        var context = Context(temp.Path) with
        {
            PermissionDecision = ToolPermissionDecision.Allow("permission_rule_allow", "allowed by rule"),
        };

        var started = await ExecuteAsync(tool, new { command, arguments }, context);

        Assert.True(started.Success, started.Content);
        Assert.Single(manager.ActiveJobIds);
    }

    [Fact]
    public async Task JobStop_KillsARunningProcess()
    {
        using var temp = new TempDirectory();
        using var manager = new BackgroundJobManager();
        var start = new JobStartTool(manager);
        var output = new JobOutputTool(manager);
        var stop = new JobStopTool(manager);
        var (command, arguments) = LongRunningCommand();

        var started = await ExecuteAsync(
            start,
            new { command, arguments },
            Context(temp.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow)));
        Assert.True(started.Success, started.Content);
        var jobId = manager.ActiveJobIds.Single();

        var beforeStop = await ExecuteAsync(output, new { job_id = jobId, wait_seconds = 0 }, Context(temp.Path));
        Assert.True(beforeStop.Success, beforeStop.Content);
        Assert.Contains("running", beforeStop.Content, StringComparison.Ordinal);

        var stopped = await ExecuteAsync(stop, new { job_id = jobId }, Context(temp.Path));
        Assert.True(stopped.Success, stopped.Content);

        var afterStop = await ExecuteAsync(output, new { job_id = jobId, wait_seconds = 0 }, Context(temp.Path));
        Assert.True(afterStop.Success, afterStop.Content);
        Assert.Contains("stopped", afterStop.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(": running", afterStop.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownJobIds_ReportFailureWithTheActiveJobList()
    {
        using var temp = new TempDirectory();
        using var manager = new BackgroundJobManager();
        var output = new JobOutputTool(manager);
        var stop = new JobStopTool(manager);

        var unknownRead = await ExecuteAsync(output, new { job_id = "job-99" }, Context(temp.Path));
        Assert.False(unknownRead.Success);
        Assert.Equal("unknown_job", unknownRead.ErrorCode);
        Assert.Contains("Known jobs: (none).", unknownRead.Content, StringComparison.Ordinal);

        var started = manager.Start(temp.Path, "cmd", "/c exit 0", temp.Path, "quick");
        if (started.Success)
        {
            // The running job may finish before the call; either way the id stays addressable.
            var unknownStop = await ExecuteAsync(stop, new { job_id = "job-404" }, Context(temp.Path));
            Assert.False(unknownStop.Success);
            Assert.Equal("unknown_job", unknownStop.ErrorCode);
            Assert.Contains(started.JobId!, unknownStop.Content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ToolArguments_ValidateBoundsAndSyntax()
    {
        using var temp = new TempDirectory();
        using var manager = new BackgroundJobManager();

        var start = new JobStartTool(manager);
        var output = new JobOutputTool(manager);
        var stop = new JobStopTool(manager);

        foreach (var (tool, args) in new (ITool, object)[]
        {
            (start, new { }),
            (start, new { command = "   " }),
            (start, new { command = "dotnet", label = new string('x', 101) }),
            (output, new { }),
            (output, new { job_id = " " }),
            (output, new { job_id = "job-1", wait_seconds = 31 }),
            (output, new { job_id = "job-1", wait_seconds = -1 }),
            (output, new { job_id = "job-1", max_chars = 499 }),
            (output, new { job_id = "job-1", max_chars = 16_001 }),
            (stop, new { }),
            (stop, new { job_id = "" }),
        })
        {
            var result = await ExecuteAsync(tool, args, Context(temp.Path));
            Assert.False(result.Success, $"{tool.Definition.Name} accepted {JsonSerializer.Serialize(args)}.");
            Assert.Equal("invalid_arguments", result.ErrorCode);
        }

        var shellSyntax = await ExecuteAsync(
            start,
            new { command = "dotnet", arguments = "build && dir" },
            Context(temp.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow)));
        Assert.False(shellSyntax.Success);
        Assert.Equal("unsupported_command_syntax", shellSyntax.ErrorCode);

        var missingDirectory = await ExecuteAsync(
            start,
            new { command = "dotnet", working_directory = "missing-dir" },
            Context(temp.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow)));
        Assert.False(missingDirectory.Success);
        Assert.Equal("not_found", missingDirectory.ErrorCode);
    }

    [Fact]
    public async Task RingBuffer_DropsOldOutputAndReportsOverflow()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDirectory();
        using var manager = new BackgroundJobManager(bufferCapacityCharacters: 2048);
        var output = new JobOutputTool(manager);
        var started = manager.Start(
            temp.Path,
            "cmd",
            "/c for /L %i in (1,1,300) do @echo line-%i-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxx",
            temp.Path,
            "spam");
        Assert.True(started.Success, started.Error);

        var combined = new StringBuilder();
        var longestRead = 0;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var read = await ExecuteAsync(
                output,
                new { job_id = started.JobId!, wait_seconds = 2, max_chars = 16000 },
                Context(temp.Path));
            Assert.True(read.Success, read.Content);
            combined.AppendLine(read.Content);
            longestRead = Math.Max(longestRead, read.Content.Length);
            if (read.Content.Contains("exited with code", StringComparison.Ordinal))
            {
                break;
            }
        }

        var content = combined.ToString();
        Assert.Contains("Earlier output was dropped", content, StringComparison.Ordinal);
        Assert.Contains("line-300-", content, StringComparison.Ordinal);
        Assert.True(longestRead < 5000, $"Expected bounded output per read, got {longestRead} chars.");
    }

    [Fact]
    public async Task ManagerDispose_KillsJobsAndRejectsNewStarts()
    {
        using var temp = new TempDirectory();
        var manager = new BackgroundJobManager();
        var (command, arguments) = LongRunningCommand();
        var started = manager.Start(temp.Path, command, arguments, temp.Path, "sleep");
        Assert.True(started.Success, started.Error);
        Assert.Single(manager.ActiveJobIds);

        manager.Dispose();
        manager.Dispose();

        Assert.Empty(manager.ActiveJobIds);
        var afterDispose = manager.Start(temp.Path, command, arguments, temp.Path, "late");
        Assert.False(afterDispose.Success);
        Assert.Contains("shutting down", afterDispose.Error, StringComparison.Ordinal);
    }

    private static ToolExecutionContext Context(
        string workspaceRoot,
        Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>>? approval = null) => new()
        {
            WorkspaceRoot = workspaceRoot,
            TaskId = "task-1",
            ApprovalHandler = approval,
        };

    private static Task<ToolResult> ExecuteAsync(ITool tool, object arguments, ToolExecutionContext context)
    {
        var call = new ToolCall("call-" + Guid.NewGuid().ToString("N")[..8], tool.Definition.Name, JsonSerializer.Serialize(arguments));
        return tool.ExecuteAsync(new ToolInvocation(call, context), CancellationToken.None);
    }

    private static (string Command, string Arguments) EchoCommand(string text) =>
        OperatingSystem.IsWindows() ? ("cmd", $"/c echo {text}") : ("/bin/sh", $"-c \"echo {text}\"");

    private static (string Command, string Arguments) LongRunningCommand() =>
        OperatingSystem.IsWindows() ? ("ping", "-n 30 127.0.0.1") : ("/bin/sleep", "30");
}
