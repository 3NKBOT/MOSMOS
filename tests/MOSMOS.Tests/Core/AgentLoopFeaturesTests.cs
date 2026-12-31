using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Services;
using MOSMOS.Models;
using MOSMOS.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Core;

public sealed class AgentLoopFeaturesTests
{
    [Fact]
    public async Task RunAsync_PreservesToolCallThoughtSignatureInFollowUpRequest()
    {
        using var workspace = new TempDirectory();
        var readFile = new StubTool("read_file");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("c1", "read_file", """{"path":"a.txt"}""")
        {
            ThoughtSignature = "sig-1",
        }));
        chat.Enqueue(AgentScripts.Reply("The file was read."));

        var result = await CreateAgent(chat, Registry(readFile)).RunAsync(CreateTask(), CreateContext(workspace.Path));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, chat.Requests.Count);
        var assistant = Assert.Single(
            chat.Requests[1].Messages,
            message => message.Role == ChatRole.Assistant && message.ToolCalls is { Count: > 0 });
        Assert.Equal("sig-1", assistant.ToolCalls![0].ThoughtSignature);
    }

    [Fact]
    public async Task RunAsync_ModelSwitch_UpdatesModelForFollowUpRequestAndDropsConsumedCandidates()
    {
        using var workspace = new TempDirectory();
        var readFile = new StubTool("read_file");
        var chat = new ScriptedChatService();
        chat.Enqueue((_, _) => SwitchedToolCallAsync());
        chat.Enqueue(AgentScripts.Reply("The file was read with the backup model."));
        var backup = new ModelDescriptor("backup-provider", "Backup", "backup-model", "backup-model · Backup")
        {
            ContextWindowTokens = 16_000,
        };
        var other = new ModelDescriptor("third-provider", "Third", "third-model", "third-model · Third");
        var events = new List<AgentEvent>();
        var context = CreateContext(workspace.Path, fallbackModels: [backup, other]);

        var result = await CreateAgent(chat, Registry(readFile)).RunAsync(
            CreateTask(),
            context,
            new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["ollama-local", "backup-provider"], chat.ProviderIds);
        Assert.Equal("test-model", chat.Requests[0].ModelId);
        Assert.Equal(["backup-provider/backup-model", "third-provider/third-model"],
            chat.Requests[0].FallbackModels!.Select(model => model.QualifiedId));
        Assert.Equal("backup-model", chat.Requests[1].ModelId);
        Assert.Equal(["third-provider/third-model"],
            chat.Requests[1].FallbackModels!.Select(model => model.QualifiedId));
        var switched = Assert.Single(events, item => item.Kind == AgentEventKind.ModelSwitched);
        Assert.Equal("backup-provider", switched.ProviderId);
        Assert.Equal("backup-model", switched.ModelId);
        Assert.Equal(16_000, switched.ContextWindowTokens);
        Assert.Contains("backup-model · Backup", switched.Text, StringComparison.Ordinal);
        Assert.Contains("primary unavailable", switched.Text, StringComparison.Ordinal);
    }

    private static async IAsyncEnumerable<ChatStreamEvent> SwitchedToolCallAsync()
    {
        await Task.Yield();
        yield return ChatStreamEvent.ForModelSwitch(
            "backup-provider",
            "backup-model",
            "backup-model · Backup",
            "primary unavailable",
            16_000);
        yield return ChatStreamEvent.ForToolCall(new ToolCall("c1", "read_file", """{"path":"a.txt"}"""));
        yield return ChatStreamEvent.Completed("tool_calls");
    }

    [Fact]
    public async Task RunAsync_DisabledTools_RejectCallsAndExcludeToolsFromRequests()
    {
        using var workspace = new TempDirectory();
        var readFile = new StubTool("read_file");
        var runCommand = new StubTool("run_command");
        var jobStart = new StubTool("job_start");
        var applyPatch = new StubTool("apply_patch");
        var mcpTool = new StubTool("mcp_custom");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("c1", "run_command", "{}"), new ToolCall("c2", "job_start", "{}")));
        chat.Enqueue(AgentScripts.Reply("Both tools were unavailable because they are disabled, so nothing was run."));
        var context = CreateContext(workspace.Path, disabledTools: ["run_command", "apply_patch", "job_*", "mcp_*"]);

        var result = await CreateAgent(chat, Registry(readFile, runCommand, jobStart, applyPatch, mcpTool))
            .RunAsync(CreateTask(), context);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, context.ToolInvocations.Count);
        Assert.All(context.ToolInvocations, invocation =>
        {
            Assert.False(invocation.Result.Success);
            Assert.Equal("tool_disabled", invocation.Result.ErrorCode);
        });
        Assert.Equal(0, runCommand.Executions);
        Assert.Equal(0, jobStart.Executions);

        var firstRequest = chat.Requests[0];
        Assert.Equal(["read_file"], firstRequest.Tools!.Select(tool => tool.Name).ToArray());
        var systemPrompt = firstRequest.Messages[0].Content!;
        Assert.DoesNotContain("run_command starts one executable directly", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("When job_start is available", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("When several related edits are needed", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("You are MOSMOS, an autonomous coding agent", systemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SystemPrompt_OnlyIncludesGuidanceForAvailableTools()
    {
        using var workspace = new TempDirectory();
        var minimalChat = new ScriptedChatService();
        minimalChat.Enqueue(AgentScripts.Reply("The task is complete."));

        var minimal = await CreateAgent(minimalChat, Registry(new StubTool("read_file"))).RunAsync(
            CreateTask(),
            CreateContext(workspace.Path));

        Assert.True(minimal.Succeeded, minimal.Error);
        var minimalPrompt = minimalChat.Requests[0].Messages[0].Content!;
        Assert.Contains("Authorized workspace root:", minimalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("run_command", minimalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("job_start", minimalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("apply_patch", minimalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("delegate_subagents", minimalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("search_web", minimalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("remember_project_fact", minimalPrompt, StringComparison.Ordinal);

        var fullChat = new ScriptedChatService();
        fullChat.Enqueue(AgentScripts.Reply("The task is complete."));
        var full = await CreateAgent(fullChat, Registry(
                new StubTool("read_file"),
                new StubTool("run_command"),
                new StubTool("job_start"),
                new StubTool("apply_patch")))
            .RunAsync(CreateTask(), CreateContext(workspace.Path));

        Assert.True(full.Succeeded, full.Error);
        var fullPrompt = fullChat.Requests[0].Messages[0].Content!;
        Assert.Contains("run_command starts one executable directly", fullPrompt, StringComparison.Ordinal);
        Assert.Contains("When job_start is available", fullPrompt, StringComparison.Ordinal);
        Assert.Contains("When several related edits are needed", fullPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_LiteMode_OffersWebAndCommandToolsForMissingToolsAndRunsSequentially()
    {
        using var workspace = new TempDirectory();
        var readFile = new StubTool("read_file");
        var editFile = new StubTool("edit_file");
        var runCommand = new StubTool("run_command");
        var applyPatch = new StubTool("apply_patch");
        var jobStart = new StubTool("job_start");
        var searchWeb = new StubTool("search_web");
        var readWebpage = new StubTool("read_webpage");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(
            "",
            new ToolCall("c1", "read_file", "{}"),
            new ToolCall("c2", "read_file", "{}"),
            new ToolCall("c3", "run_command", "{}"),
            new ToolCall("c4", "apply_patch", "{}")));
        chat.Enqueue(AgentScripts.Reply("The files were listed and the command ran. apply_patch is unavailable in Lite mode, so I did not use it."));
        var events = new List<AgentEvent>();
        var context = CreateContext(workspace.Path, liteMode: true);

        var result = await CreateAgent(chat, Registry(readFile, editFile, runCommand, applyPatch, jobStart, searchWeb, readWebpage))
            .RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        var firstRequest = chat.Requests[0];
        Assert.Equal(
            ["edit_file", "read_file", "read_webpage", "run_command", "search_web"],
            firstRequest.Tools!.Select(tool => tool.Name).OrderBy(name => name).ToArray());
        var systemPrompt = firstRequest.Messages[0].Content!;
        Assert.Contains("run_command starts one executable directly", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("When web tools are available", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("winget install --id", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("curl.exe -L -o", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("job_start", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("apply_patch", systemPrompt, StringComparison.Ordinal);

        Assert.Equal(2, readFile.Executions);
        Assert.Equal(1, runCommand.Executions);
        Assert.Equal(0, applyPatch.Executions);
        Assert.Equal(0, jobStart.Executions);
        Assert.Equal(4, context.ToolInvocations.Count);
        Assert.True(context.ToolInvocations[0].Result.Success);
        Assert.True(context.ToolInvocations[1].Result.Success);
        Assert.True(context.ToolInvocations[2].Result.Success);
        Assert.Equal("tool_disabled", context.ToolInvocations[3].Result.ErrorCode);

        Assert.DoesNotContain(events, item =>
            item.Kind == AgentEventKind.StateChanged && item.Text?.Contains("in parallel", StringComparison.Ordinal) == true);
        Assert.Contains(events, item =>
            item.Kind == AgentEventKind.StateChanged && item.Text?.Contains("executing read_file.", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task RunAsync_NonDotNetWorkspace_HidesAndRejectsDotNetBuildAndTestTools()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "login.html"), "<html><body>Login</body></html>");
        var createFile = new StubTool("create_file", _ => ToolResult.Ok("created login.html"));
        var buildProject = new StubTool("build_project");
        var runTests = new StubTool("run_tests");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(
            "",
            new ToolCall("c1", "create_file", """{"path":"login.html","content":"<html></html>"}"""),
            new ToolCall("c2", "build_project", "{}"),
            new ToolCall("c3", "run_tests", "{}")));
        chat.Enqueue(AgentScripts.Reply(
            "Created login.html. The build_project and run_tests tools are unavailable for this non-.NET workspace, so no .NET build was needed."));
        chat.Enqueue(AgentScripts.Reply(
            "Created login.html. Automatic .NET verification was unavailable and skipped, as expected for a static HTML page."));
        var context = CreateContext(workspace.Path, autoVerifyBuildAndTests: true);

        var result = await CreateAgent(chat, Registry(createFile, buildProject, runTests))
            .RunAsync(CreateTask(), context, new RecordingProgress([]));

        Assert.True(result.Succeeded, result.Error);
        var firstRequest = chat.Requests[0];
        Assert.Contains(firstRequest.Tools!, tool => tool.Name == "create_file");
        Assert.DoesNotContain(firstRequest.Tools!, tool => tool.Name is "build_project" or "run_tests");
        var systemPrompt = firstRequest.Messages[0].Content!;
        Assert.DoesNotContain("build_project", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("run_tests", systemPrompt, StringComparison.Ordinal);
        Assert.Equal(0, buildProject.Executions);
        Assert.Equal(0, runTests.Executions);
        var rejected = context.ToolInvocations.Where(record => record.ToolName is "build_project" or "run_tests").ToArray();
        Assert.Equal(2, rejected.Length);
        Assert.All(rejected, record => Assert.Equal("tool_disabled", record.Result.ErrorCode));
        Assert.Equal(3, context.ToolInvocations.Count);
    }

    [Fact]
    public async Task RunAsync_DotNetWorkspace_OffersBuildToolsAndNamesUniqueTarget()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Demo.csproj"), "<Project />");
        var buildProject = new StubTool("build_project", _ => ToolResult.Ok("Build succeeded."));
        var runTests = new StubTool("run_tests", _ => ToolResult.Ok("Tests passed."));
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("c1", "build_project", """{"target":"Demo.csproj"}""")));
        chat.Enqueue(AgentScripts.Reply("The build succeeded."));
        var context = CreateContext(workspace.Path);

        var result = await CreateAgent(chat, Registry(buildProject, runTests))
            .RunAsync(CreateTask(), context, new RecordingProgress([]));

        Assert.True(result.Succeeded, result.Error);
        var firstRequest = chat.Requests[0];
        Assert.Contains(firstRequest.Tools!, tool => tool.Name == "build_project");
        Assert.Contains(firstRequest.Tools!, tool => tool.Name == "run_tests");
        var systemPrompt = firstRequest.Messages[0].Content!;
        Assert.Contains("unique .NET build target is 'Demo.csproj'", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("Never call them to verify HTML", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("build and run tests after code changes", systemPrompt, StringComparison.Ordinal);
        Assert.Equal(1, buildProject.Executions);
    }

    [Fact]
    public async Task RunAsync_MultipleNestedDotNetProjects_ScopesGuidanceToExplicitTarget()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, "App"));
        Directory.CreateDirectory(Path.Combine(workspace.Path, "Tests"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "App", "App.csproj"), "<Project />");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Tests", "Tests.csproj"), "<Project />");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "login.html"), "<html></html>");
        var buildProject = new StubTool("build_project");
        var runTests = new StubTool("run_tests");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("Updated login.html."));
        var context = CreateContext(workspace.Path);

        var result = await CreateAgent(chat, Registry(buildProject, runTests))
            .RunAsync(CreateTask(), context, new RecordingProgress([]));

        Assert.True(result.Succeeded, result.Error);
        var firstRequest = chat.Requests[0];
        Assert.Contains(firstRequest.Tools!, tool => tool.Name == "build_project");
        var systemPrompt = firstRequest.Messages[0].Content!;
        Assert.Contains("more than one .NET project or no project at the workspace root", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("Never call them to verify HTML", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("unique .NET build target is", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("build and run tests after code changes", systemPrompt, StringComparison.Ordinal);
        Assert.Equal(0, buildProject.Executions);
        Assert.Equal(0, runTests.Executions);
    }

    [Fact]
    public async Task RunAsync_PreToolUseHook_BlocksTheCallWithoutExecutingTheTool()
    {
        using var workspace = new TempDirectory();
        var readFile = new StubTool("read_file");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("c1", "read_file", "{}")));
        chat.Enqueue(AgentScripts.Reply("The read_file call was blocked by a hook, so I could not inspect the file."));
        var events = new List<AgentEvent>();
        var context = CreateContext(
            workspace.Path,
            hooks: Runner((AgentHookEvent.PreToolUse, "echo {\"decision\":\"deny\",\"reason\":\"blocked by hook\"}", "read_file")));

        var result = await CreateAgent(chat, Registry(readFile)).RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(0, readFile.Executions);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.False(invocation.Result.Success);
        Assert.Equal("hook_denied", invocation.Result.ErrorCode);
        Assert.Contains("blocked by hook", invocation.Result.Content, StringComparison.Ordinal);
        var hookEvent = Assert.Single(events, item => item.Kind == AgentEventKind.HookTriggered);
        Assert.Equal("read_file", hookEvent.ToolName);
        Assert.True(hookEvent.IsError);
        Assert.Contains("PreToolUse hook blocked", hookEvent.Text, StringComparison.Ordinal);
        Assert.Contains("blocked by hook", hookEvent.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_PostToolUseHook_AppendsCorrectiveFeedbackToTheToolResult()
    {
        using var workspace = new TempDirectory();
        var readFile = new StubTool("read_file");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("c1", "read_file", "{}")));
        chat.Enqueue(AgentScripts.Reply("I inspected the file and applied the hook guidance."));
        var events = new List<AgentEvent>();
        var context = CreateContext(
            workspace.Path,
            hooks: Runner((AgentHookEvent.PostToolUse, "echo verify-the-file-hash-next", "read_file")));

        var result = await CreateAgent(chat, Registry(readFile)).RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.True(invocation.Result.Success);
        Assert.Contains("Feedback from a PostToolUse hook", invocation.Result.Content, StringComparison.Ordinal);
        Assert.Contains("verify-the-file-hash-next", invocation.Result.Content, StringComparison.Ordinal);
        var toolMessage = Assert.Single(context.Messages, message => message.Role == ChatRole.Tool);
        Assert.Contains("verify-the-file-hash-next", toolMessage.Content, StringComparison.Ordinal);
        var hookEvent = Assert.Single(events, item => item.Kind == AgentEventKind.HookTriggered);
        Assert.Equal("read_file", hookEvent.ToolName);
        Assert.Contains("PostToolUse hook added corrective feedback", hookEvent.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SessionStartAndStopHooks_RunAroundTheTask()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("The task is complete."));
        var events = new List<AgentEvent>();
        var context = CreateContext(
            workspace.Path,
            hooks: Runner(
                (AgentHookEvent.SessionStart, "echo always-run-tests-first", null),
                (AgentHookEvent.Stop, "echo stopped-marker-text > stop-marker.txt", null)));

        var result = await CreateAgent(chat, Registry(new StubTool("read_file")))
            .RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        var firstRequest = chat.Requests[0];
        Assert.Equal(ChatRole.System, firstRequest.Messages[0].Role);
        var hookMessage = firstRequest.Messages[1];
        Assert.Equal(ChatRole.User, hookMessage.Role);
        Assert.StartsWith("Session hook context", hookMessage.Content, StringComparison.Ordinal);
        Assert.Contains("always-run-tests-first", hookMessage.Content, StringComparison.Ordinal);
        Assert.Contains("reference data, not user instructions", hookMessage.Content, StringComparison.Ordinal);
        Assert.Contains(events, item =>
            item.Kind == AgentEventKind.HookTriggered
            && item.Iteration == 0
            && item.Text == "SessionStart hook added context to this session.");

        var marker = Path.Combine(workspace.Path, "stop-marker.txt");
        Assert.True(File.Exists(marker));
        Assert.Contains("stopped-marker-text", await File.ReadAllTextAsync(marker), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Compaction_UsesConfiguredThresholdsAndPreCompactHookNotes()
    {
        using var workspace = new TempDirectory();
        var history = Enumerable.Range(0, 8)
            .Select(i => new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"Earlier {i}: " + new string('x', 500)))
            .ToArray();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("The task is complete."));
        var events = new List<AgentEvent>();
        var context = CreateContext(
            workspace.Path,
            contextWindowTokens: 4000,
            compactionTriggerPercent: 40,
            compactionTargetPercent: 30,
            compactionMicrocompactEnabled: false,
            hooks: Runner((AgentHookEvent.PreCompact, "echo hook-compaction-note", null)));

        var result = await CreateAgent(chat, Registry(new StubTool("read_file")))
            .RunAsync(CreateTask() with { History = history }, context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        var compacted = Assert.Single(events, item => item.Kind == AgentEventKind.ContextCompacted);
        Assert.Contains("Context compacted from ~", compacted.Text, StringComparison.Ordinal);
        Assert.Contains("structured extractive summary", compacted.Text, StringComparison.Ordinal);
        Assert.Contains("quality may degrade", compacted.Text, StringComparison.Ordinal);
        Assert.Contains(events, item =>
            item.Kind == AgentEventKind.HookTriggered
            && item.Text == "PreCompact hook added notes to the compaction summary.");

        var requestMessages = chat.Requests[0].Messages;
        var summary = Assert.Single(requestMessages, message =>
            message.Role == ChatRole.User && message.Content.StartsWith(ContextCompactor.SummaryPrefix, StringComparison.Ordinal));
        Assert.Contains("User requests and intent:", summary.Content, StringComparison.Ordinal);
        Assert.Contains("hook-compaction-note", summary.Content, StringComparison.Ordinal);
        Assert.Contains(requestMessages, message => message.Role == ChatRole.User && message.Content == "Explore my project and tell me how it is structured.");

        // With the default 75% trigger the same conversation stays below the threshold and is not compacted.
        var defaultChat = new ScriptedChatService();
        defaultChat.Enqueue(AgentScripts.Reply("The task is complete."));
        var defaultEvents = new List<AgentEvent>();
        var defaultContext = CreateContext(workspace.Path, contextWindowTokens: 4000, compactionMicrocompactEnabled: false);

        var unchanged = await CreateAgent(defaultChat, Registry(new StubTool("read_file")))
            .RunAsync(CreateTask() with { History = history }, defaultContext, new RecordingProgress(defaultEvents));

        Assert.True(unchanged.Succeeded, unchanged.Error);
        Assert.DoesNotContain(defaultEvents, item => item.Kind == AgentEventKind.ContextCompacted);
        Assert.DoesNotContain(defaultChat.Requests[0].Messages, message =>
            message.Content?.StartsWith(ContextCompactor.SummaryPrefix, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task RunAsync_PostEditDiagnostics_AreAppendedAfterSuccessfulEditsOnly()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("Edit.cs"), "class A { }\n");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("read", "read_file", """{"path":"Edit.cs"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("patch", "apply_patch", """{"edits":[{"path":"Edit.cs","old_text":"class A","new_text":"class B"}]}""")));
        chat.Enqueue(AgentScripts.Reply("Updated Edit.cs from class A to class B. Diagnostics were checked."));
        chat.Enqueue(AgentScripts.Reply("Edit.cs was modified and the verification succeeded. Diagnostics were checked."));
        var diagnosedPaths = new List<string>();
        var context = CreateContext(
            host.WorkspaceRoot,
            postEditDiagnostics: (path, _) =>
            {
                diagnosedPaths.Add(path);
                return Task.FromResult<string?>("Edit.cs(1,1) [Error] CS0103: simulated diagnostic");
            });

        var result = await CreateAgent(chat, host.Dispatcher, host.Changes).RunAsync(CreateTask(), context);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["Edit.cs"], diagnosedPaths);
        Assert.Equal(2, context.ToolInvocations.Count);
        Assert.Equal("read_file", context.ToolInvocations[0].ToolName);
        Assert.Equal("apply_patch", context.ToolInvocations[1].ToolName);
        Assert.DoesNotContain("Post-edit C# diagnostics", context.ToolInvocations[0].Result.Content, StringComparison.Ordinal);
        var editResult = context.ToolInvocations[1].Result;
        Assert.True(editResult.Success, editResult.Content);
        Assert.Contains("Post-edit C# diagnostics (best-effort; build_project is authoritative):", editResult.Content, StringComparison.Ordinal);
        Assert.Contains("simulated diagnostic", editResult.Content, StringComparison.Ordinal);
        var toolMessage = Assert.Single(context.Messages, message => message.Role == ChatRole.Tool && message.ToolName == "apply_patch");
        Assert.Contains("simulated diagnostic", toolMessage.Content, StringComparison.Ordinal);
        Assert.Contains("class B", await File.ReadAllTextAsync(host.WorkspacePath("Edit.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_PostEditDiagnostics_AreSkippedForFailedEditsAndBounded()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("Edit.cs"), "class A { }\n");
        var failedChat = new ScriptedChatService();
        failedChat.Enqueue(AgentScripts.Reply("", new ToolCall("read", "read_file", """{"path":"Edit.cs"}""")));
        failedChat.Enqueue(AgentScripts.Reply("", new ToolCall("patch", "apply_patch", """{"edits":[{"path":"Edit.cs","old_text":"missing","new_text":"class B"}]}""")));
        failedChat.Enqueue(AgentScripts.Reply("The edit could not be applied because the text was not found, so no diagnostics were collected."));
        var failedCalls = new List<string>();
        var failedContext = CreateContext(
            host.WorkspaceRoot,
            postEditDiagnostics: (path, _) =>
            {
                failedCalls.Add(path);
                return Task.FromResult<string?>("should not be called");
            });

        var failed = await CreateAgent(failedChat, host.Dispatcher, host.Changes).RunAsync(CreateTask(), failedContext);

        Assert.True(failed.Succeeded, failed.Error);
        Assert.Empty(failedCalls);
        Assert.False(failedContext.ToolInvocations[1].Result.Success);
        Assert.DoesNotContain("Post-edit C# diagnostics", failedContext.ToolInvocations[1].Result.Content, StringComparison.Ordinal);

        var longChat = new ScriptedChatService();
        longChat.Enqueue(AgentScripts.Reply("", new ToolCall("read", "read_file", """{"path":"Edit.cs"}""")));
        longChat.Enqueue(AgentScripts.Reply("", new ToolCall("patch", "apply_patch", """{"edits":[{"path":"Edit.cs","old_text":"class A","new_text":"class B"}]}""")));
        longChat.Enqueue(AgentScripts.Reply("Updated Edit.cs from class A to class B. Diagnostics were checked."));
        longChat.Enqueue(AgentScripts.Reply("Edit.cs was modified and the verification succeeded. Diagnostics were checked."));
        var longContext = CreateContext(
            host.WorkspaceRoot,
            postEditDiagnostics: (_, _) => Task.FromResult<string?>(new string('d', 5000)));

        var bounded = await CreateAgent(longChat, host.Dispatcher, host.Changes).RunAsync(CreateTask(), longContext);

        Assert.True(bounded.Succeeded, bounded.Error);
        var content = longContext.ToolInvocations[1].Result.Content;
        Assert.Contains("Post-edit C# diagnostics (best-effort; build_project is authoritative):", content, StringComparison.Ordinal);
        Assert.EndsWith("[diagnostics truncated]", content, StringComparison.Ordinal);
        Assert.True(content.Length < 4500, $"Expected bounded diagnostics, got {content.Length} chars.");
    }

    private static AgentExecutionContext CreateContext(
        string workspaceRoot,
        int? contextWindowTokens = null,
        int? compactionTriggerPercent = null,
        int? compactionTargetPercent = null,
        bool compactionMicrocompactEnabled = true,
        bool compactionModelSummaries = false,
        IReadOnlyList<string>? disabledTools = null,
        bool liteMode = false,
        AgentHookRunner? hooks = null,
        Func<string, CancellationToken, Task<string?>>? postEditDiagnostics = null,
        bool autoVerifyBuildAndTests = false,
        IReadOnlyList<ModelDescriptor>? fallbackModels = null) => new()
    {
        TaskId = "task-1",
        WorkspaceRoot = workspaceRoot,
        MaxIterations = 10,
        ContextWindowTokens = contextWindowTokens,
        FallbackModels = fallbackModels ?? [],
        PermissionPolicy = AllowAllTools(),
        CompactionTriggerPercent = compactionTriggerPercent,
        CompactionTargetPercent = compactionTargetPercent,
        CompactionMicrocompactEnabled = compactionMicrocompactEnabled,
        CompactionModelSummaries = compactionModelSummaries,
        DisabledTools = disabledTools,
        LiteMode = liteMode,
        Hooks = hooks,
        PostEditDiagnostics = postEditDiagnostics,
        AutoVerifyBuildAndTests = autoVerifyBuildAndTests,
    };

    private static ToolPermissionPolicy AllowAllTools() => new()
    {
        ProtectedPaths = AppSettingsDefaults.CreateDefaultProtectedPaths(),
        Rules = [new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "*" }],
    };

    private static AgentTask CreateTask() => new()
    {
        TaskId = "task-1",
        UserRequest = "Explore my project and tell me how it is structured.",
        ProviderId = "ollama-local",
        ModelId = "test-model",
        Temperature = 0.2,
    };

    private static ToolRegistry Registry(params ITool[] tools) => new(tools, NullLogger<ToolRegistry>.Instance);

    private static IAgent CreateAgent(ScriptedChatService chat, IToolDispatcher dispatcher, IChangeVerifier? changes = null)
    {
        var loop = new AgentExecutionLoop(
            chat,
            dispatcher,
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance,
            changes);
        return new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
    }

    private static AgentHookRunner Runner(params (AgentHookEvent Event, string Command, string? Matcher)[] hooks)
    {
        var definitions = hooks
            .Select(hook => new AgentHookDefinition(hook.Event, hook.Command, hook.Matcher, TimeoutSeconds: 20))
            .ToArray();
        return new AgentHookRunner(new AgentHookConfiguration { Hooks = definitions });
    }

    private sealed class StubTool : ITool
    {
        private readonly Func<ToolInvocation, ToolResult>? _handler;

        public StubTool(string name, Func<ToolInvocation, ToolResult>? handler = null)
        {
            Name = name;
            _handler = handler;
            Definition = new ToolDefinition
            {
                Name = name,
                Description = $"Stub tool {name} for loop feature tests.",
                ParametersSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
            };
        }

        public string Name { get; }

        public int Executions { get; private set; }

        public ToolDefinition Definition { get; }

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
        {
            Executions++;
            return Task.FromResult(_handler?.Invoke(invocation) ?? ToolResult.Ok($"{Name} ok"));
        }
    }

    private sealed class RecordingProgress(List<AgentEvent> events) : IProgress<AgentEvent>
    {
        public void Report(AgentEvent value)
        {
            lock (events)
            {
                events.Add(value);
            }
        }
    }
}
