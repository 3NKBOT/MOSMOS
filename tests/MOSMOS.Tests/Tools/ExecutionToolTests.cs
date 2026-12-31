using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.DependencyInjection;
using MOSMOS.Tools.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace MOSMOS.Tests.Tools;

public sealed class ExecutionToolTests
{
    [Fact]
    public async Task RunCommand_WithoutApprovalHandler_DeniesByDefaultAndNeverStartsProcess()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner();
        var tool = new RunCommandTool(runner);

        var result = await InvokeAsync(
            tool,
            CreateContext(workspace.Path),
            """{"command":"dotnet","arguments":"--version"}""");

        Assert.False(result.Success);
        Assert.Equal("approval_denied", result.ErrorCode);
        Assert.Contains("No approval handler", result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task RunCommand_WhenApprovalDenied_ReturnsReasonAndNeverStartsProcess()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner();
        var tool = new RunCommandTool(runner);
        ToolApprovalRequest? captured = null;

        var result = await InvokeAsync(
            tool,
            CreateContext(workspace.Path, (request, _) =>
            {
                captured = request;
                return Task.FromResult(ToolApprovalDecision.Deny("not on this machine"));
            }),
            """{"command":"dotnet","arguments":"--version","timeout_seconds":90}""");

        Assert.False(result.Success);
        Assert.Equal("approval_denied", result.ErrorCode);
        Assert.Contains("not on this machine", result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Empty(runner.Requests);

        Assert.NotNull(captured);
        Assert.Equal("run_command", captured!.ToolName);
        Assert.Equal("Run command: dotnet --version", captured.Operation);
        Assert.Equal(workspace.Path, captured.Path);
        Assert.Contains("Working directory: " + workspace.Path, captured.Details, StringComparison.Ordinal);
        Assert.Contains("Timeout: 90s", captured.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_WhenApprovalHandlerThrowsOrReturnsNull_IsTreatedAsDenied()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner();
        var tool = new RunCommandTool(runner);

        var thrown = await InvokeAsync(
            tool,
            CreateContext(workspace.Path, (_, _) => throw new InvalidOperationException("dialog failed")),
            """{"command":"dotnet"}""");

        Assert.False(thrown.Success);
        Assert.Equal("approval_denied", thrown.ErrorCode);
        Assert.Contains("dialog failed", thrown.ErrorMessage!, StringComparison.Ordinal);

        var nullDecision = await InvokeAsync(
            tool,
            CreateContext(workspace.Path, (_, _) => Task.FromResult<ToolApprovalDecision>(null!)),
            """{"command":"dotnet"}""");

        Assert.False(nullDecision.Success);
        Assert.Equal("approval_denied", nullDecision.ErrorCode);
        Assert.Contains("no decision", nullDecision.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task RunCommand_Approved_RunsProcessInWorkspaceAndFormatsOutput()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult
        {
            ExitCode = 0,
            StandardOutput = "dotnet 10.0.405\n",
            StandardError = "warning: something\n",
            Elapsed = TimeSpan.FromSeconds(1.5),
        });
        var tool = new RunCommandTool(runner);

        var result = await InvokeAsync(
            tool,
            CreateContext(workspace.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow)),
            """{"command":"  dotnet  ","arguments":"--version"}""");

        Assert.True(result.Success, result.ErrorMessage);
        var request = Assert.Single(runner.Requests);
        Assert.Equal("dotnet", request.FileName);
        Assert.Equal("--version", request.Arguments);
        Assert.Equal(workspace.Path, request.WorkingDirectory);
        Assert.Equal(TimeSpan.FromSeconds(60), request.Timeout);
        Assert.Equal(4_000, request.MaxOutputCharacters);

        Assert.Equal("Command 'dotnet' exited with code 0.", result.Summary);
        Assert.Contains("Exit code: 0", result.Content, StringComparison.Ordinal);
        Assert.Contains("dotnet 10.0.405", result.Content, StringComparison.Ordinal);
        Assert.Contains("Standard error:", result.Content, StringComparison.Ordinal);
        Assert.Contains("warning: something", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_TimeoutSeconds_IsPassedToProcessRunnerAndMissingArgumentsDefaultToEmpty()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner();
        var tool = new RunCommandTool(runner);

        var result = await InvokeAsync(
            tool,
            CreateContext(workspace.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow)),
            """{"command":"dotnet","timeout_seconds":120}""");

        Assert.True(result.Success, result.ErrorMessage);
        var request = Assert.Single(runner.Requests);
        Assert.Equal(string.Empty, request.Arguments);
        Assert.Equal(TimeSpan.FromSeconds(120), request.Timeout);
    }

    [Fact]
    public async Task RunCommand_FailedTimeoutOrTruncatedResult_IsMappedCorrectly()
    {
        using var workspace = new TempDirectory();
        var context = CreateContext(workspace.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow));

        var nonZero = await InvokeAsync(
            new RunCommandTool(new FakeProcessRunner(_ => new ProcessExecutionResult { ExitCode = 2, StandardOutput = "boom\n" })),
            context,
            """{"command":"dotnet"}""");
        Assert.False(nonZero.Success);
        Assert.Equal("command_failed", nonZero.ErrorCode);
        Assert.Contains("Exit code: 2", nonZero.Content, StringComparison.Ordinal);
        Assert.Contains("boom", nonZero.Content, StringComparison.Ordinal);

        var timedOut = await InvokeAsync(
            new RunCommandTool(new FakeProcessRunner(_ => new ProcessExecutionResult
            {
                ExitCode = -1,
                TimedOut = true,
                ErrorMessage = "Process timed out after 60s.",
                Elapsed = TimeSpan.FromSeconds(60),
            })),
            context,
            """{"command":"dotnet"}""");
        Assert.False(timedOut.Success);
        Assert.Equal("command_failed", timedOut.ErrorCode);
        Assert.Contains("Process timed out after 60s.", timedOut.Content, StringComparison.Ordinal);

        var truncated = await InvokeAsync(
            new RunCommandTool(new FakeProcessRunner(_ => new ProcessExecutionResult
            {
                ExitCode = 0,
                StandardOutput = "partial",
                OutputTruncated = true,
            })),
            context,
            """{"command":"dotnet"}""");
        Assert.True(truncated.Success, truncated.ErrorMessage);
        Assert.Contains("[Output truncated]", truncated.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_TruncatedOutput_ReportsSavedFullOutputPath()
    {
        using var workspace = new TempDirectory();
        var logPath = Path.Combine(workspace.Path, ".mosmos", "tool-output", "run-command-test.log");
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult
        {
            ExitCode = 0,
            StandardOutput = "partial",
            OutputTruncated = true,
            FullOutputLogPath = logPath,
        });
        var tool = new RunCommandTool(runner);

        var result = await InvokeAsync(
            tool,
            CreateContext(workspace.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow)),
            """{"command":"dotnet"}""");

        Assert.True(result.Success, result.ErrorMessage);
        var request = Assert.Single(runner.Requests);
        Assert.NotNull(request.FullOutputLogPath);
        Assert.StartsWith(
            Path.Combine(workspace.Path, ".mosmos", "tool-output"),
            request.FullOutputLogPath!,
            StringComparison.Ordinal);
        Assert.Contains("[Output truncated]", result.Content, StringComparison.Ordinal);
        Assert.Contains("Full output saved to: .mosmos/tool-output/run-command-test.log", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_NormalizesWholeCommandLineAndStripsDuplicatedExecutable()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner();
        var tool = new RunCommandTool(runner);
        var approvals = new List<ToolApprovalRequest>();
        var context = CreateContext(workspace.Path, (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(ToolApprovalDecision.Allow);
        });

        var whole = await InvokeAsync(
            tool,
            context,
            """{"command":"  dotnet build  ","arguments":"  -c Release  "}""");
        var duplicated = await InvokeAsync(
            tool,
            context,
            """{"command":"cmake","arguments":"cmake --version"}""");
        var fullDuplicated = await InvokeAsync(
            tool,
            context,
            """{"command":"where where qmake"}""");

        Assert.True(whole.Success, whole.ErrorMessage);
        Assert.True(duplicated.Success, duplicated.ErrorMessage);
        Assert.True(fullDuplicated.Success, fullDuplicated.ErrorMessage);
        Assert.Equal(3, runner.Requests.Count);
        Assert.Equal("dotnet", runner.Requests[0].FileName);
        Assert.Equal("build -c Release", runner.Requests[0].Arguments);
        Assert.Equal("cmake", runner.Requests[1].FileName);
        Assert.Equal("--version", runner.Requests[1].Arguments);
        Assert.Equal("where", runner.Requests[2].FileName);
        Assert.Equal("qmake", runner.Requests[2].Arguments);

        Assert.Equal(3, approvals.Count);
        Assert.Equal("Run command: dotnet build -c Release", approvals[0].Operation);
        Assert.Equal("dotnet build -c Release", approvals[0].CommandLine);
        Assert.Equal("Run command: cmake --version", approvals[1].Operation);
        Assert.Equal("cmake --version", approvals[1].CommandLine);
        Assert.Equal("Run command: where qmake", approvals[2].Operation);
        Assert.Equal("where qmake", approvals[2].CommandLine);
        Assert.Equal("Command 'dotnet' exited with code 0.", whole.Summary);
    }

    [Theory]
    [InlineData("""{"command":"cd src && app.exe --help"}""", "does not use a shell")]
    [InlineData("""{"command":"dir dir /s *.o 2>nul"}""", "does not use a shell")]
    [InlineData("""{"command":"dotnet","arguments":"test && echo done"}""", "does not use a shell")]
    [InlineData("""{"command":"dir","arguments":"dir /s"}""", "'dir'")]
    [InlineData("""{"command":"cd","arguments":"src"}""", "'cd'")]
    public async Task RunCommand_ShellSyntaxAndWindowsBuiltIns_AreRejectedBeforeApproval(
        string argumentsJson,
        string expectedMessagePart)
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner();
        var approvals = 0;
        var context = CreateContext(workspace.Path, (_, _) =>
        {
            approvals++;
            return Task.FromResult(ToolApprovalDecision.Allow);
        });

        var result = await InvokeAsync(new RunCommandTool(runner), context, argumentsJson);

        Assert.False(result.Success);
        Assert.Equal("unsupported_command_syntax", result.ErrorCode);
        Assert.Contains(expectedMessagePart, result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Contains("'command'", result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Contains("'arguments'", result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal(0, approvals);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task RunCommand_FailedStart_AddsActionableWithoutShellHint()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult
        {
            ExitCode = -1,
            ErrorMessage = "Failed to start 'missing-tool': The system cannot find the file specified.",
        });
        var tool = new RunCommandTool(runner);

        var result = await InvokeAsync(
            tool,
            CreateContext(workspace.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow)),
            """{"command":"missing-tool"}""");

        Assert.False(result.Success);
        Assert.Equal("command_failed", result.ErrorCode);
        Assert.Contains("Failed to start 'missing-tool'", result.Content, StringComparison.Ordinal);
        Assert.Contains("Hint:", result.Content, StringComparison.Ordinal);
        Assert.Contains("instead of using shell syntax", result.Content, StringComparison.Ordinal);
        Assert.Contains("If the executable is not installed", result.Content, StringComparison.Ordinal);
        Assert.Contains("search_web and read_webpage when available", result.Content, StringComparison.Ordinal);
        Assert.Contains("winget install --id", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_WorkingDirectory_IsResolvedInsideWorkspaceAndShownInApproval()
    {
        using var workspace = new TempDirectory();
        var sub = Path.Combine(workspace.Path, "web");
        Directory.CreateDirectory(sub);
        var runner = new FakeProcessRunner();
        var tool = new RunCommandTool(runner);
        ToolApprovalRequest? captured = null;

        var result = await InvokeAsync(
            tool,
            CreateContext(workspace.Path, (request, _) =>
            {
                captured = request;
                return Task.FromResult(ToolApprovalDecision.Allow);
            }),
            """{"command":"dotnet","working_directory":"web","timeout_seconds":900}""");

        Assert.True(result.Success, result.ErrorMessage);
        var request = Assert.Single(runner.Requests);
        Assert.Equal(sub, request.WorkingDirectory);
        Assert.Equal(TimeSpan.FromSeconds(900), request.Timeout);
        Assert.NotNull(captured);
        Assert.Equal(sub, captured!.Path);
        Assert.Contains("Working directory: " + sub, captured.Details, StringComparison.Ordinal);
        Assert.Contains("Timeout: 900s", captured.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCommand_WorkingDirectory_OutsideWorkspaceMissingOrFile_IsRejectedBeforeApproval()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "file.txt"), "x");
        var runner = new FakeProcessRunner();
        var tool = new RunCommandTool(runner);
        var approvals = 0;
        var context = CreateContext(workspace.Path, (_, _) =>
        {
            approvals++;
            return Task.FromResult(ToolApprovalDecision.Allow);
        });

        var traversal = await InvokeAsync(tool, context, """{"command":"dotnet","working_directory":"../outside"}""");
        Assert.False(traversal.Success);
        Assert.Equal("access_denied", traversal.ErrorCode);

        var missing = await InvokeAsync(tool, context, """{"command":"dotnet","working_directory":"missing"}""");
        Assert.False(missing.Success);
        Assert.Equal("not_found", missing.ErrorCode);

        var file = await InvokeAsync(tool, context, """{"command":"dotnet","working_directory":"file.txt"}""");
        Assert.False(file.Success);
        Assert.Equal("not_a_directory", file.ErrorCode);

        Assert.Equal(0, approvals);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task RunCommand_StreamsProcessOutputToProgressCallback()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner(request =>
        {
            request.OnOutput?.Invoke(new ProcessOutputChunk("hello", false));
            request.OnOutput?.Invoke(new ProcessOutputChunk("warn", true));
            return new ProcessExecutionResult { ExitCode = 0, StandardOutput = "hello\n" };
        });
        var reported = new List<string>();

        var result = await InvokeAsync(
            new RunCommandTool(runner),
            CreateContext(workspace.Path, (_, _) => Task.FromResult(ToolApprovalDecision.Allow), reported.Add),
            """{"command":"dotnet"}""");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["hello", "[stderr] warn"], reported);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"command":"   "}""", false)]
    [InlineData("""{"command":42}""", false)]
    [InlineData("""{"command":"dotnet","timeout_seconds":4}""", false)]
    [InlineData("""{"command":"dotnet","timeout_seconds":901}""", false)]
    [InlineData("""{"command":"dotnet","timeout_seconds":"60"}""", false)]
    [InlineData("""{"command":"dotnet","working_directory":42}""", false)]
    [InlineData("""{"command":"dotnet","timeout_seconds":5}""", true)]
    [InlineData("""{"command":"dotnet","timeout_seconds":300}""", true)]
    [InlineData("""{"command":"dotnet","timeout_seconds":900}""", true)]
    public void RunCommand_Validation_EnforcesRequiredCommandAndTimeoutRange(string argumentsJson, bool expectedValid)
    {
        var tool = new RunCommandTool(new FakeProcessRunner());

        var validation = tool.ValidateArguments(argumentsJson);

        Assert.Equal(expectedValid, validation.IsValid);
        if (!expectedValid)
        {
            Assert.False(string.IsNullOrWhiteSpace(validation.ErrorMessage));
        }
    }

    [Fact]
    public async Task BuildProject_DefaultArguments_RunDotnetBuildWithDebugAndNologo()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Demo.csproj"), "<Project />");
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult
        {
            ExitCode = 0,
            StandardOutput = "Build succeeded.\n",
            Elapsed = TimeSpan.FromSeconds(2.5),
        });
        var tool = new BuildProjectTool(runner);

        var result = await InvokeAsync(tool, CreateContext(workspace.Path), "{}");

        Assert.True(result.Success, result.ErrorMessage);
        var request = Assert.Single(runner.Requests);
        Assert.Equal("dotnet", request.FileName);
        Assert.Equal("build -c Debug --nologo", request.Arguments);
        Assert.Equal(workspace.Path, request.WorkingDirectory);
        Assert.Equal(TimeSpan.FromSeconds(300), request.Timeout);
        Assert.Equal(4_000, request.MaxOutputCharacters);
        Assert.Contains("Build succeeded (Debug)", result.Summary, StringComparison.Ordinal);
        Assert.Contains("Build succeeded.", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildProject_WithTargetAndRelease_BuildsTheResolvedTarget()
    {
        using var workspace = new TempDirectory();
        var target = Path.Combine(workspace.Path, "src", "App.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "<Project />");
        var runner = new FakeProcessRunner();
        var tool = new BuildProjectTool(runner);

        var result = await InvokeAsync(
            tool,
            CreateContext(workspace.Path),
            """{"target":"src/App.csproj","configuration":"Release"}""");

        Assert.True(result.Success, result.ErrorMessage);
        var request = Assert.Single(runner.Requests);
        Assert.Equal($"build \"{target}\" -c Release --nologo", request.Arguments);
        Assert.Contains("Build succeeded (Release)", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildProject_FailingExitCode_ReturnsBuildFailedWithDiagnostics()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Demo.csproj"), "<Project />");
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult
        {
            ExitCode = 1,
            StandardOutput = "error CS1002: ; expected\n",
            StandardError = "msbuild detail\n",
        });
        var tool = new BuildProjectTool(runner);

        var result = await InvokeAsync(tool, CreateContext(workspace.Path), "{}");

        Assert.False(result.Success);
        Assert.Equal("build_failed", result.ErrorCode);
        Assert.Contains("Exit code: 1", result.Content, StringComparison.Ordinal);
        Assert.Contains("error CS1002: ; expected", result.Content, StringComparison.Ordinal);
        Assert.Contains("Standard error:", result.Content, StringComparison.Ordinal);
        Assert.Contains("msbuild detail", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildProject_MissingOrEscapingTarget_IsRejectedWithoutStartingProcess()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner();
        var tool = new BuildProjectTool(runner);
        var context = CreateContext(workspace.Path);

        var missing = await InvokeAsync(tool, context, """{"target":"missing.csproj"}""");
        Assert.False(missing.Success);
        Assert.Equal("not_found", missing.ErrorCode);

        var traversal = await InvokeAsync(tool, context, """{"target":"../outside.csproj"}""");
        Assert.False(traversal.Success);
        Assert.Equal("access_denied", traversal.ErrorCode);

        var absoluteOutside = Path.Combine(Path.GetDirectoryName(workspace.Path)!, "outside.csproj");
        var absolute = await InvokeAsync(tool, context, JsonSerializer.Serialize(new { target = absoluteOutside }));
        Assert.False(absolute.Success);
        Assert.Equal("access_denied", absolute.ErrorCode);

        Assert.Empty(runner.Requests);
    }

    [Theory]
    [InlineData("build_project")]
    [InlineData("run_tests")]
    public async Task BuildAndTestTools_WithoutTargetOrDotNetProject_FailWithoutStartingProcess(string toolName)
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "index.html"), "<html></html>");
        var runner = new FakeProcessRunner();
        ITool tool = toolName == "build_project" ? new BuildProjectTool(runner) : new RunTestsTool(runner);

        var result = await InvokeAsync(tool, CreateContext(workspace.Path), "{}");

        Assert.False(result.Success);
        Assert.Equal("no_project", result.ErrorCode);
        Assert.Contains("do not use it to verify HTML", result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Empty(runner.Requests);
    }

    [Theory]
    [InlineData("build_project")]
    [InlineData("run_tests")]
    public async Task BuildAndTestTools_WithoutTargetInWorkspaceWithNestedProject_SuggestTarget(string toolName)
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, "src", "App"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "src", "App", "App.csproj"), "<Project />");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "login.html"), "<html></html>");
        var runner = new FakeProcessRunner();
        ITool tool = toolName == "build_project" ? new BuildProjectTool(runner) : new RunTestsTool(runner);

        var result = await InvokeAsync(tool, CreateContext(workspace.Path), "{}");

        Assert.False(result.Success);
        Assert.Equal("no_project", result.ErrorCode);
        Assert.Contains("src/App/App.csproj", result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Empty(runner.Requests);
    }

    [Theory]
    [InlineData("Profile")]
    [InlineData("Debugger")]
    [InlineData("1")]
    public void BuildProjectAndRunTests_RejectUnsupportedConfiguration(string configuration)
    {
        var arguments = JsonSerializer.Serialize(new { configuration });
        var runner = new FakeProcessRunner();

        var buildValidation = new BuildProjectTool(runner).ValidateArguments(arguments);
        var testValidation = new RunTestsTool(runner).ValidateArguments(arguments);

        Assert.False(buildValidation.IsValid);
        Assert.False(testValidation.IsValid);
        Assert.Contains("Debug", buildValidation.ErrorMessage!, StringComparison.Ordinal);
        Assert.Contains("Release", testValidation.ErrorMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunTests_DefaultArguments_RunDotnetTestWithDebugAndNologo()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Demo.csproj"), "<Project />");
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult
        {
            ExitCode = 0,
            StandardOutput = "Passed! - Failed: 0, Passed: 130\n",
            Elapsed = TimeSpan.FromSeconds(4),
        });
        var tool = new RunTestsTool(runner);

        var result = await InvokeAsync(tool, CreateContext(workspace.Path), "{}");

        Assert.True(result.Success, result.ErrorMessage);
        var request = Assert.Single(runner.Requests);
        Assert.Equal("dotnet", request.FileName);
        Assert.Equal("test -c Debug --nologo", request.Arguments);
        Assert.Equal(workspace.Path, request.WorkingDirectory);
        Assert.Equal(TimeSpan.FromSeconds(180), request.Timeout);
        Assert.Equal(4_000, request.MaxOutputCharacters);
        Assert.Contains("Test command completed successfully (Debug)", result.Summary, StringComparison.Ordinal);
        Assert.Contains("Passed! - Failed: 0", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunTests_WithTargetFilterAndRelease_EscapesFilterAndResolvesTarget()
    {
        using var workspace = new TempDirectory();
        var target = Path.Combine(workspace.Path, "tests", "App.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "<Project />");
        var runner = new FakeProcessRunner();
        var tool = new RunTestsTool(runner);

        var result = await InvokeAsync(
            tool,
            CreateContext(workspace.Path),
            """{"target":"tests/App.Tests.csproj","filter":"FullyQualifiedName~Calc\"ulator","configuration":"Release"}""");

        Assert.True(result.Success, result.ErrorMessage);
        var request = Assert.Single(runner.Requests);
        Assert.Equal(
            "test \"" + target + "\" -c Release --nologo --filter \"FullyQualifiedName~Calc\\\"ulator\"",
            request.Arguments);
    }

    [Fact]
    public async Task RunTests_FailingExitCode_ReturnsTestsFailed()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Demo.csproj"), "<Project />");
        var runner = new FakeProcessRunner(_ => new ProcessExecutionResult
        {
            ExitCode = 1,
            StandardOutput = "Failed! - Failed: 1, Passed: 129\n",
            StandardError = "failed assertion detail\n",
        });
        var tool = new RunTestsTool(runner);

        var result = await InvokeAsync(tool, CreateContext(workspace.Path), "{}");

        Assert.False(result.Success);
        Assert.Equal("tests_failed", result.ErrorCode);
        Assert.Contains("Failed! - Failed: 1", result.Content, StringComparison.Ordinal);
        Assert.Contains("failed assertion detail", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunTests_MissingOrEscapingTarget_IsRejectedWithoutStartingProcess()
    {
        using var workspace = new TempDirectory();
        var runner = new FakeProcessRunner();
        var tool = new RunTestsTool(runner);
        var context = CreateContext(workspace.Path);

        var missing = await InvokeAsync(tool, context, """{"target":"missing.csproj"}""");
        Assert.False(missing.Success);
        Assert.Equal("not_found", missing.ErrorCode);

        var traversal = await InvokeAsync(tool, context, """{"target":"../outside.csproj"}""");
        Assert.False(traversal.Success);
        Assert.Equal("access_denied", traversal.ErrorCode);

        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task BuildProjectAndRunTests_PassTimeoutAndStreamOutput()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Demo.csproj"), "<Project />");
        var reported = new List<string>();
        var runner = new FakeProcessRunner(request =>
        {
            request.OnOutput?.Invoke(new ProcessOutputChunk("line from " + request.Arguments, false));
            return new ProcessExecutionResult { ExitCode = 0, StandardOutput = "ok\n" };
        });
        var context = CreateContext(workspace.Path, output: reported.Add);

        var build = await InvokeAsync(new BuildProjectTool(runner), context, """{"timeout_seconds":600}""");
        var tests = await InvokeAsync(new RunTestsTool(runner), context, """{"timeout_seconds":450}""");

        Assert.True(build.Success, build.ErrorMessage);
        Assert.True(tests.Success, tests.ErrorMessage);
        Assert.Equal(2, runner.Requests.Count);
        Assert.Equal(TimeSpan.FromSeconds(600), runner.Requests[0].Timeout);
        Assert.Equal(TimeSpan.FromSeconds(450), runner.Requests[1].Timeout);
        Assert.All(runner.Requests, request => Assert.NotNull(request.OnOutput));
        Assert.Equal(["line from build -c Debug --nologo", "line from test -c Debug --nologo"], reported);
    }

    [Fact]
    public void BuildProjectAndRunTests_ValidateTimeoutRange()
    {
        var runner = new FakeProcessRunner();
        var build = new BuildProjectTool(runner);
        var tests = new RunTestsTool(runner);

        foreach (var invalid in new[]
        {
            """{"timeout_seconds":4}""",
            """{"timeout_seconds":901}""",
            """{"timeout_seconds":"60"}""",
        })
        {
            Assert.False(build.ValidateArguments(invalid).IsValid);
            Assert.False(tests.ValidateArguments(invalid).IsValid);
        }

        foreach (var valid in new[]
        {
            "{}",
            """{"timeout_seconds":5}""",
            """{"timeout_seconds":900}""",
        })
        {
            Assert.True(build.ValidateArguments(valid).IsValid);
            Assert.True(tests.ValidateArguments(valid).IsValid);
        }
    }

    [Fact]
    public void AddMOSMOSExecution_RegistersExecutionToolsAndRebuildsTheDispatcher()
    {
        using var temp = new TempDirectory();
        var services = new ServiceCollection();
        services.AddLogging();
        var paths = new MOSMOSPaths(Path.Combine(temp.Path, "appdata"));
        services.AddSingleton(paths);
        services.AddSingleton<IApplicationDataPaths>(paths);
        services.AddSingleton<IProcessRunner>(new FakeProcessRunner());
        services.AddMOSMOSTools();
        services.AddMOSMOSEditing();
        services.AddMOSMOSExecution();

        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IToolDispatcher>();

        Assert.Equal(
            [
                "apply_patch", "ask_user", "build_project", "create_file", "delete_file", "edit_file", "get_file_info",
                "get_project_structure", "job_output", "job_start", "job_stop", "list_files", "read_file",
                "replace_text", "run_command", "run_tests", "search_files", "write_file",
            ],
            dispatcher.GetTools().Select(tool => tool.Name).ToArray());
        Assert.Equal(18, provider.GetServices<ITool>().Count());
    }

    private static ToolExecutionContext CreateContext(
        string workspaceRoot,
        Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>>? approval = null,
        Action<string>? output = null) => new()
        {
            WorkspaceRoot = workspaceRoot,
            MaxOutputCharacters = 4_000,
            ApprovalHandler = approval,
            ReportOutputProgress = output,
        };

    private static Task<ToolResult> InvokeAsync(ITool tool, ToolExecutionContext context, string argumentsJson)
    {
        var validation = tool.ValidateArguments(argumentsJson);
        Assert.True(validation.IsValid, validation.ErrorMessage);
        var call = new ToolCall("call-1", tool.Definition.Name, argumentsJson);
        return tool.ExecuteAsync(new ToolInvocation(call, context), CancellationToken.None);
    }

    private sealed class FakeProcessRunner(Func<ProcessExecutionRequest, ProcessExecutionResult>? handler = null) : IProcessRunner
    {
        public List<ProcessExecutionRequest> Requests { get; } = [];

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var result = handler?.Invoke(request) ?? new ProcessExecutionResult { ExitCode = 0 };
            return Task.FromResult(result);
        }
    }
}
