using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Core.DependencyInjection;
using MOSMOS.Models;
using MOSMOS.Tests.Tools;
using MOSMOS.Tools;
using MOSMOS.Tools.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Core;

public sealed class AgentOrchestratorTests
{
    [Fact]
    public async Task RunAsync_CompactsHistoryBeforeCallingTheModel()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("The task is complete."));
        var task = CreateTask() with
        {
            History = Enumerable.Range(0, 100)
                .Select(i => new ChatMessage(ChatRole.User, $"Earlier {i}: " + new string('x', 1000)))
                .ToArray()
        };
        var events = new List<AgentEvent>();
        var result = await CreateAgent(chat).RunAsync(task, CreateContext(workspace.Path, compactionModelSummaries: false), new RecordingProgress(events));
        Assert.True(result.Succeeded, result.Error);
        Assert.Contains(events, item => item.Kind == AgentEventKind.ContextCompacted);
        var request = Assert.Single(chat.Requests);
        Assert.Contains(request.Messages, message => message.Content.StartsWith("Earlier conversation and tool activity"));
        Assert.Contains(request.Messages, message => message.Role == ChatRole.User && message.Content == task.UserRequest);
    }

    [Fact]
    public async Task RunAsync_CompactionKeepsTheLatestToolResultInsteadOfRepeatingToolCalls()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "large_output", """{"path":"first.txt"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-2", "large_output", """{"path":"second.txt"}""")));
        chat.Enqueue(AgentScripts.Reply("Both files were inspected through large_output and the task is complete."));
        var agent = CreateAgent(chat, ToolFrameworkTests.CreateRegistry(new LargeOutputTool()));
        var context = CreateContext(workspace.Path, contextWindowTokens: 8192, policy: AllowTools("large_output"), compactionModelSummaries: false);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(3, result.Iterations);
        Assert.Equal(3, chat.Requests.Count);
        var thirdRequest = chat.Requests[2];
        var latestToolResult = Assert.Single(thirdRequest.Messages, message => message.ToolCallId == "call-2");
        Assert.Equal(ChatRole.Tool, latestToolResult.Role);
        Assert.Contains("second.txt", latestToolResult.Content, StringComparison.Ordinal);
        Assert.True(latestToolResult.Content.Length > 10_000);
        Assert.Contains(thirdRequest.Messages, message => message.Role == ChatRole.User && message.Content == "Explore my project and tell me how it is structured.");
    }

    [Fact]
    public async Task RunAsync_ToolOutputProgress_IsEmittedWithTheRunningToolIdentity()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("stream-1", "streaming_tool", "{}")));
        chat.Enqueue(AgentScripts.Reply("Done."));
        var agent = CreateAgent(chat, ToolFrameworkTests.CreateRegistry(new StreamingTool()));
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), CreateContext(workspace.Path, policy: AllowTools("streaming_tool")), new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        var outputs = events.Where(item => item.Kind == AgentEventKind.ToolOutput).ToArray();
        Assert.Equal(2, outputs.Length);
        Assert.Equal("first line", outputs[0].Text);
        Assert.Equal("second line", outputs[1].Text);
        Assert.All(outputs, item =>
        {
            Assert.Equal("stream-1", item.ToolCallId);
            Assert.Equal("streaming_tool", item.ToolName);
            Assert.Equal(1, item.Iteration);
        });
    }

    [Fact]
    public async Task RunAsync_CreatesAndEditsProjectFile_ReportsChanges()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "Unrelated project notes");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("list", "list_files", """{"path":"."}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("create", "create_file",
            """{"path":"Calculator.cs","content":"public class Calculator { public int Add(int a, int b) => a + b; }"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("read", "read_file", """{"path":"Calculator.cs"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("edit", "replace_text",
            """{"path":"Calculator.cs","search_text":"a + b;","replacement":"a + b; public int Power(int a, int b) => (int)System.Math.Pow(a, b);"}""")));
        chat.Enqueue(AgentScripts.Reply("Created and updated Calculator.cs with Add and Power methods."));
        chat.Enqueue(AgentScripts.Reply("Calculator.cs was created and updated with Add and Power. The changes were verified."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(CreateTask() with { UserRequest = "Create Calculator and add Power." },
            CreateContext(host.WorkspaceRoot));

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("Power", await File.ReadAllTextAsync(host.WorkspacePath("Calculator.cs")), StringComparison.Ordinal);
        Assert.Equal("Unrelated project notes", await File.ReadAllTextAsync(host.WorkspacePath("README.md")));
        var changes = host.Changes.GetChanges(host.WorkspaceRoot);
        Assert.Equal(2, changes.Count);
        Assert.All(changes, change => Assert.False(string.IsNullOrEmpty(change.UnifiedDiff)));

        var editRollback = await host.Changes.RollbackChangeAsync(host.WorkspaceRoot, changes[0].Id);
        Assert.True(editRollback.Success, editRollback.Message);
        Assert.DoesNotContain("Power", await File.ReadAllTextAsync(host.WorkspacePath("Calculator.cs")), StringComparison.Ordinal);
        var createRollback = await host.Changes.RollbackChangeAsync(host.WorkspaceRoot, changes[1].Id);
        Assert.True(createRollback.Success, createRollback.Message);
        Assert.False(File.Exists(host.WorkspacePath("Calculator.cs")));
        Assert.Equal("Unrelated project notes", await File.ReadAllTextAsync(host.WorkspacePath("README.md")));
    }

    [Fact]
    public async Task RunAsync_ModifiesExistingFile_RollbackRestoresExactOriginalContentAndLeavesUnrelatedUnchanged()
    {
        using var host = new EditingTestHost();
        const string originalCalculator = "public class Calculator\n{\n    public int Add(int a, int b) => a + b;\n}\n";
        const string unrelatedNotes = "Keep these notes untouched.\n";
        await File.WriteAllTextAsync(host.WorkspacePath("Calculator.cs"), originalCalculator);
        await File.WriteAllTextAsync(host.WorkspacePath("NOTES.md"), unrelatedNotes);

        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("read", "read_file", """{"path":"Calculator.cs"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("edit", "replace_text",
            """{"path":"Calculator.cs","search_text":"a + b;","replacement":"a + b;\n    public int Subtract(int a, int b) => a - b;"}""")));
        chat.Enqueue(AgentScripts.Reply("Added Subtract to Calculator.cs."));
        chat.Enqueue(AgentScripts.Reply("Calculator.cs was updated with Subtract. The changes were verified."));

        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(CreateTask() with { UserRequest = "Add Subtract to Calculator.cs." },
            CreateContext(host.WorkspaceRoot));

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("Subtract", await File.ReadAllTextAsync(host.WorkspacePath("Calculator.cs")), StringComparison.Ordinal);

        var changes = host.Changes.GetChanges(host.WorkspaceRoot);
        Assert.Single(changes);

        var rollback = await host.Changes.RollbackChangeAsync(host.WorkspaceRoot, changes[0].Id);
        Assert.True(rollback.Success, rollback.Message);
        Assert.Equal(originalCalculator, await File.ReadAllTextAsync(host.WorkspacePath("Calculator.cs")));
        Assert.Equal(unrelatedNotes, await File.ReadAllTextAsync(host.WorkspacePath("NOTES.md")));
    }

    [Fact]
    public async Task RunAsync_ExternalEditAfterAgentChange_RollbackReportsConflictAndPreservesExternalEdit()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("Calculator.cs"), "public class Calculator { }\n");

        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("read", "read_file", """{"path":"Calculator.cs"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("edit", "replace_text",
            """{"path":"Calculator.cs","search_text":"{ }","replacement":"{ public int Add(int a, int b) => a + b; }"}""")));
        chat.Enqueue(AgentScripts.Reply("Added Add to Calculator.cs."));
        chat.Enqueue(AgentScripts.Reply("Calculator.cs was updated with Add. The changes were verified."));

        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(CreateTask() with { UserRequest = "Add Add to Calculator.cs." },
            CreateContext(host.WorkspaceRoot));

        Assert.True(result.Succeeded, result.Error);

        const string externalContent = "public class Calculator { /* user external edit */ }\n";
        await File.WriteAllTextAsync(host.WorkspacePath("Calculator.cs"), externalContent);

        var changes = host.Changes.GetChanges(host.WorkspaceRoot);
        Assert.Single(changes);

        var rollback = await host.Changes.RollbackChangeAsync(host.WorkspaceRoot, changes[0].Id);
        Assert.False(rollback.Success);
        Assert.Equal(FileChangeStatus.Conflict, host.Changes.GetChanges(host.WorkspaceRoot)[0].Status);
        Assert.Equal(externalContent, await File.ReadAllTextAsync(host.WorkspacePath("Calculator.cs")));
    }

    [Fact]
    public async Task RunAsync_DisposableProjectAcceptanceWorkflow_CreateVerifyEditRollback()
    {
        using var host = new EditingTestHost();
        const string unrelatedContent = "# Disposable Project\n";
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), unrelatedContent);

        var chat = new ScriptedChatService();
        // Turn 1: inspect project, create Calculator.cs with Add, Subtract, Multiply, Divide (with div-by-zero handling)
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("list-1", "list_files", """{"path":"."}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("create-1", "create_file",
            """{"path":"Calculator.cs","content":"public class Calculator\n{\n    public int Add(int a, int b) => a + b;\n    public int Subtract(int a, int b) => a - b;\n    public int Multiply(int a, int b) => a * b;\n    public double Divide(int a, int b) => b == 0 ? throw new System.DivideByZeroException() : (double)a / b;\n}\n"}""")));
        chat.Enqueue(AgentScripts.Reply("Created Calculator.cs with Add, Subtract, Multiply, and Divide."));
        chat.Enqueue(AgentScripts.Reply("Calculator.cs was created and verified."));

        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var firstResult = await agent.RunAsync(
            CreateTask() with { UserRequest = "Inspect the project and create Calculator.cs with Add, Subtract, Multiply, and Divide including division-by-zero handling." },
            CreateContext(host.WorkspaceRoot));

        Assert.True(firstResult.Succeeded, firstResult.Error);
        var createdText = await File.ReadAllTextAsync(host.WorkspacePath("Calculator.cs"));
        Assert.Contains("DivideByZeroException", createdText, StringComparison.Ordinal);
        var changesAfterCreate = host.Changes.GetChanges(host.WorkspaceRoot);
        Assert.Single(changesAfterCreate);
        Assert.False(string.IsNullOrEmpty(changesAfterCreate[0].UnifiedDiff));

        // Turn 2: add Power to Calculator.cs
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("read-2", "read_file", """{"path":"Calculator.cs"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("edit-2", "replace_text",
            """{"path":"Calculator.cs","search_text":"(double)a / b;","replacement":"(double)a / b;\n    public double Power(double a, double b) => System.Math.Pow(a, b);"}""")));
        chat.Enqueue(AgentScripts.Reply("Added Power to Calculator.cs."));
        chat.Enqueue(AgentScripts.Reply("Calculator.cs was updated with Power and verified."));

        var secondResult = await agent.RunAsync(
            CreateTask() with { UserRequest = "Add Power to Calculator.cs." },
            CreateContext(host.WorkspaceRoot));

        Assert.True(secondResult.Succeeded, secondResult.Error);
        var updatedText = await File.ReadAllTextAsync(host.WorkspacePath("Calculator.cs"));
        Assert.Contains("Power", updatedText, StringComparison.Ordinal);
        var changesAfterEdit = host.Changes.GetChanges(host.WorkspaceRoot);
        Assert.Equal(2, changesAfterEdit.Count);
        Assert.False(string.IsNullOrEmpty(changesAfterEdit[0].UnifiedDiff));

        // Roll back both changes and confirm original project is restored
        var rollbackEdit = await host.Changes.RollbackChangeAsync(host.WorkspaceRoot, changesAfterEdit[0].Id);
        Assert.True(rollbackEdit.Success, rollbackEdit.Message);
        var rollbackCreate = await host.Changes.RollbackChangeAsync(host.WorkspaceRoot, changesAfterEdit[1].Id);
        Assert.True(rollbackCreate.Success, rollbackCreate.Message);

        Assert.False(File.Exists(host.WorkspacePath("Calculator.cs")));
        Assert.Equal(unrelatedContent, await File.ReadAllTextAsync(host.WorkspacePath("README.md")));
    }

    [Fact]
    public async Task RunAsync_RepeatedInspection_EncouragesUsingExistingResult()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "Example project");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("first", "list_files", """{"path":"."}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("second", "list_files", """{"path":"."}""")));
        chat.Enqueue(AgentScripts.Reply("The project contains README.md."));

        var result = await CreateAgent(chat).RunAsync(CreateTask(), CreateContext(workspace.Path));

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains(chat.Requests[2].Messages, message =>
            message.Role == ChatRole.User && message.Content.Contains("repeated the same inspection", StringComparison.Ordinal));
        Assert.DoesNotContain(chat.Requests[1].Messages, message =>
            message.Content.Contains("repeated the same inspection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_RepeatedFailedToolCall_IsNotExecutedAgainAndRemindsModel()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("first", "read_file", """{"path":"missing.txt"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("second", "read_file", """{"path":"missing.txt"}""")));
        chat.Enqueue(AgentScripts.Reply("I could not read missing.txt because it does not exist."));
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await CreateAgent(chat).RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(3, result.Iterations);
        Assert.Equal(1, result.ToolCallsExecuted);
        Assert.Equal(2, context.ToolInvocations.Count);
        Assert.Equal("not_found", context.ToolInvocations[0].Result.ErrorCode);
        Assert.Equal("repeated_failed_tool_call", context.ToolInvocations[1].Result.ErrorCode);
        Assert.Contains(events, item => item.Kind == AgentEventKind.ToolCallRejected && item.ToolCallId == "second");
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.ToolExecutionStarted && item.ToolCallId == "second");
        Assert.Contains(chat.Requests[2].Messages, message =>
            message.Role == ChatRole.Tool && message.Content.Contains("repeated_failed_tool_call", StringComparison.Ordinal));
        Assert.Contains(chat.Requests[2].Messages, message =>
            message.Role == ChatRole.User && message.Content.Contains("repeated a tool call that already failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_RepeatedInspectionAcrossInterleavedCall_StillWarns()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "Example project");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("first", "list_files", """{"path":"."}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("second", "read_file", """{"path":"README.md"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("third", "list_files", """{"path":"."}""")));
        chat.Enqueue(AgentScripts.Reply("README.md is the only file and it contains Example project."));

        var result = await CreateAgent(chat).RunAsync(CreateTask(), CreateContext(workspace.Path));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(3, result.ToolCallsExecuted);
        Assert.DoesNotContain(chat.Requests[2].Messages, message =>
            message.Role == ChatRole.User && message.Content.Contains("repeated the same inspection", StringComparison.Ordinal));
        Assert.Contains(chat.Requests[3].Messages, message =>
            message.Role == ChatRole.User && message.Content.Contains("repeated the same inspection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_SuccessfulEditClearsFailedCallMemorySoRetryCanRun()
    {
        using var workspace = new TempDirectory();
        var registry = new ToolRegistry(
            [
                new FailOnceTool("read_file"),
                new ControlledTool("create_file", new ConcurrencyState(), delayMs: 0),
            ],
            NullLogger<ToolRegistry>.Instance);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("first", "read_file", """{"path":"data.txt"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("create", "create_file", """{"path":"data.txt"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("retry", "read_file", """{"path":"data.txt"}""")));
        chat.Enqueue(AgentScripts.Reply("Created data.txt and read it successfully."));
        var context = CreateContext(workspace.Path);

        var result = await CreateAgent(chat, registry).RunAsync(CreateTask(), context);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(3, result.ToolCallsExecuted);
        Assert.Equal(3, context.ToolInvocations.Count);
        Assert.Equal("not_found", context.ToolInvocations[0].Result.ErrorCode);
        Assert.True(context.ToolInvocations[1].Result.Success, context.ToolInvocations[1].Result.ErrorMessage);
        Assert.True(context.ToolInvocations[2].Result.Success, context.ToolInvocations[2].Result.ErrorMessage);
        Assert.DoesNotContain(context.ToolInvocations, item => item.Result.ErrorCode == "repeated_failed_tool_call");
    }

    [Fact]
    public async Task RunAsync_MultiStepToolCalling_ExecutesRealToolsAndProducesFinalReport()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "# Sample\nThis is the MOSMOS agent test workspace.\n");
        Directory.CreateDirectory(Path.Combine(workspace.Path, "src"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "src", "Program.cs"), "Console.WriteLine(\"hello\");\n");

        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(
            "I will start by listing the project structure.",
            new ToolCall("call-1", "list_files", """{"recursive":true,"max_depth":3}""")));
        chat.Enqueue(AgentScripts.Reply(
            "Now I will read the README.",
            new ToolCall("call-2", "read_file", """{"path":"README.md"}""")));
        chat.Enqueue(AgentScripts.Reply(
            "The workspace is a small single-project codebase. It contains README.md at the root and a src folder with Program.cs, which prints a greeting to the console."));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(AgentState.Completed, result.FinalState);
        Assert.Equal(3, result.Iterations);
        Assert.Equal(2, result.ToolCallsExecuted);
        Assert.Contains("README.md", result.FinalResponse!, StringComparison.Ordinal);
        Assert.Equal(AgentState.Completed, context.State);

        Assert.Equal(3, chat.Requests.Count);
        Assert.Equal(["get_file_info", "get_project_structure", "list_files", "read_file", "search_files"],
            chat.Requests[0].Tools!.Select(tool => tool.Name).ToArray());

        // The first request advertises tools but carries no tool results yet.
        Assert.DoesNotContain(chat.Requests[0].Messages, message => message.Role == ChatRole.Tool);

        // The second request carries the assistant tool call and the real list_files result.
        var secondRequest = chat.Requests[1];
        var assistantWithCall = Assert.Single(
            secondRequest.Messages,
            message => message.Role == ChatRole.Assistant && message.ToolCalls is { Count: > 0 });
        Assert.Equal("call-1", Assert.Single(assistantWithCall.ToolCalls!).Id);
        var firstToolResult = Assert.Single(secondRequest.Messages, message => message.Role == ChatRole.Tool);
        Assert.Equal("call-1", firstToolResult.ToolCallId);
        Assert.Equal("list_files", firstToolResult.ToolName);
        Assert.Contains("src/Program.cs", firstToolResult.Content, StringComparison.Ordinal);
        Assert.Contains("README.md", firstToolResult.Content, StringComparison.Ordinal);

        // The third request carries both tool results, including the actual README text.
        var toolMessages = chat.Requests[2].Messages.Where(message => message.Role == ChatRole.Tool).ToList();
        Assert.Equal(2, toolMessages.Count);
        Assert.Contains("This is the MOSMOS agent test workspace.", toolMessages[1].Content, StringComparison.Ordinal);

        Assert.Equal(2, context.ToolInvocations.Count);
        Assert.All(context.ToolInvocations, invocation => Assert.True(invocation.Result.Success, invocation.Result.Content));
        Assert.Contains("src/Program.cs", context.ToolInvocations[0].Result.Content, StringComparison.Ordinal);
        Assert.Contains("2| This is the MOSMOS agent test workspace.", context.ToolInvocations[1].Result.Content, StringComparison.Ordinal);

        Assert.Contains(events, item => item.Kind == AgentEventKind.ToolExecutionStarted && item.ToolName == "list_files");
        Assert.Contains(events, item => item.Kind == AgentEventKind.ToolExecutionCompleted && item.ToolName == "read_file");
        var completedEvent = Assert.Single(events, item => item.Kind == AgentEventKind.TaskCompleted);
        Assert.Equal(result.FinalResponse, completedEvent.FinalResponse);
        Assert.True(events.Count(item => item.Kind == AgentEventKind.IterationStarted) == 3);
    }

    [Fact]
    public async Task RunAsync_UnknownToolAndInvalidArguments_AreReportedToModelAndExecutionContinues()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(
            string.Empty,
            new ToolCall("bad-1", "delete_file", """{"path":"README.md"}"""),
            new ToolCall("bad-2", "read_file", """{"path":42}""")));
        chat.Enqueue(AgentScripts.Reply(
            "I could not run delete_file because it is not a registered tool, and the read_file call had invalid arguments. Nothing was read or changed."));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, result.Iterations);
        Assert.Equal(0, result.ToolCallsExecuted);
        Assert.Equal(2, context.ToolInvocations.Count);
        Assert.Equal("unknown_tool", context.ToolInvocations[0].Result.ErrorCode);
        Assert.Equal("invalid_arguments", context.ToolInvocations[1].Result.ErrorCode);

        var rejectedEvents = events.Where(item => item.Kind == AgentEventKind.ToolCallRejected).ToList();
        Assert.Equal(2, rejectedEvents.Count);
        Assert.All(rejectedEvents, item => Assert.True(item.IsError));
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.ToolExecutionStarted);

        var toolMessages = chat.Requests[1].Messages.Where(message => message.Role == ChatRole.Tool).ToList();
        Assert.Equal(2, toolMessages.Count);
        Assert.Contains("unknown_tool", toolMessages[0].Content, StringComparison.Ordinal);
        Assert.Contains("delete_file", toolMessages[0].Content, StringComparison.Ordinal);
        Assert.Contains("invalid_arguments", toolMessages[1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ToolExecutionFailure_IsFedBackAndModelCanRecover()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(
            "Let me read the missing file.",
            new ToolCall("call-1", "read_file", """{"path":"missing.txt"}""")));
        chat.Enqueue(AgentScripts.Reply(
            "I could not read missing.txt because it was not found in the workspace. No other files were checked, so I cannot describe its contents."));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, result.Iterations);
        Assert.Equal(1, result.ToolCallsExecuted);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.False(invocation.Result.Success);
        Assert.Equal("not_found", invocation.Result.ErrorCode);
        Assert.Contains(events, item => item.Kind == AgentEventKind.ToolExecutionFailed && item.ToolName == "read_file");
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.ToolExecutionCompleted);

        var toolMessage = Assert.Single(chat.Requests[1].Messages, message => message.Role == ChatRole.Tool);
        Assert.Contains("Error (not_found)", toolMessage.Content, StringComparison.Ordinal);
        Assert.Contains("missing.txt", toolMessage.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ToolFreeResponseThatIgnoresToolFailure_IsContinuedUntilResolved()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(
            "Let me read the file.",
            new ToolCall("call-1", "read_file", """{"path":"missing.txt"}""")));
        chat.Enqueue(AgentScripts.Reply("The project looks well organized and uses a clean layered architecture."));
        chat.Enqueue(AgentScripts.Reply(
            "I could not read missing.txt because it was not found, so I cannot report its contents. I can only state that the file is absent."));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(3, result.Iterations);
        Assert.Equal(1, result.ToolCallsExecuted);
        var continuation = Assert.Single(events, item => item.Kind == AgentEventKind.ContinuationRequested);
        Assert.Contains("did not address the failed tool call", continuation.Text!, StringComparison.Ordinal);

        var followUp = chat.Requests[2].Messages[^1];
        Assert.Equal(ChatRole.User, followUp.Role);
        Assert.Contains("read_file", followUp.Content, StringComparison.Ordinal);
        Assert.Contains("missing.txt", followUp.Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Let me check the README first.")]
    [InlineData("I need to inspect the workspace layout before answering:")]
    public async Task RunAsync_ToolFreeResponseAnnouncingPendingWork_IsNotAcceptedAsCompletion(string pendingText)
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(pendingText));
        chat.Enqueue(AgentScripts.Reply("The task is complete. The workspace is ready for inspection."));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, result.Iterations);
        Assert.Equal(0, result.ToolCallsExecuted);
        Assert.Single(events, item => item.Kind == AgentEventKind.ContinuationRequested);
        Assert.Contains("more work was still pending", chat.Requests[1].Messages[^1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_EmptyModelResponse_IsNeverTreatedAsCompletion()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(string.Empty));
        chat.Enqueue(AgentScripts.Reply("Here is the final answer after the empty response."));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, result.Iterations);
        var continuation = Assert.Single(events, item => item.Kind == AgentEventKind.ContinuationRequested);
        Assert.Contains("returned an empty response", continuation.Text!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("produced no text", chat.Requests[1].Messages[^1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_MaxIterations_ReturnsIncompleteResultInsteadOfCompleting()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(string.Empty, new ToolCall("call-1", "list_files", "{}")));
        chat.Enqueue(AgentScripts.Reply(string.Empty, new ToolCall("call-2", "list_files", "{}")));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path, maxIterations: 2);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.MaxIterationsReached, result.FinalState);
        Assert.Equal(2, result.Iterations);
        Assert.Equal(2, result.ToolCallsExecuted);
        Assert.Contains("Maximum iteration limit (2)", result.Error!, StringComparison.Ordinal);
        Assert.Equal(2, chat.Requests.Count);
        Assert.Equal(AgentState.MaxIterationsReached, context.State);
        Assert.Single(events, item => item.Kind == AgentEventKind.MaxIterationsReached && item.IsError);
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.TaskCompleted);
    }

    [Fact]
    public async Task RunAsync_ModelError_ReturnsFailedResultAndPublishesFailureEvent()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Fail("upstream service returned 503"));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.Failed, result.FinalState);
        Assert.Equal(1, result.Iterations);
        Assert.Equal(0, result.ToolCallsExecuted);
        Assert.Contains("Model request failed", result.Error!, StringComparison.Ordinal);
        Assert.Contains("upstream service returned 503", result.Error!, StringComparison.Ordinal);
        var failedEvent = Assert.Single(events, item => item.Kind == AgentEventKind.TaskFailed);
        Assert.True(failedEvent.IsError);
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.TaskCompleted);
    }

    [Fact]
    public async Task RunAsync_CancellationDuringModelStream_StopsAndReturnsCancelled()
    {
        using var workspace = new TempDirectory();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Hang(started));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();
        using var cts = new CancellationTokenSource();

        var runTask = agent.RunAsync(CreateTask(), context, new RecordingProgress(events), cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.Cancelled, result.FinalState);
        Assert.Equal(1, result.Iterations);
        Assert.Equal(AgentState.Cancelled, context.State);
        Assert.Single(events, item => item.Kind == AgentEventKind.TaskCancelled);
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.TaskCompleted);
    }

    [Fact]
    public async Task RunAsync_CancellationDuringToolExecution_StopsAndReturnsCancelled()
    {
        using var workspace = new TempDirectory();
        var blockingTool = new BlockingTool();
        var dispatcher = ToolFrameworkTests.CreateRegistry(blockingTool);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(string.Empty, new ToolCall("slow-1", "blocking_tool", "{}")));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IChatService>(chat);
        services.AddMOSMOSAgent();
        services.AddSingleton<IToolDispatcher>(dispatcher);
        using var provider = services.BuildServiceProvider();
        var agent = provider.GetRequiredService<IAgent>();

        var context = CreateContext(workspace.Path, policy: AllowTools("blocking_tool"));
        var events = new List<AgentEvent>();
        using var cts = new CancellationTokenSource();

        var runTask = agent.RunAsync(CreateTask(), context, new RecordingProgress(events), cts.Token);
        await blockingTool.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.Cancelled, result.FinalState);
        Assert.Equal(0, result.ToolCallsExecuted);
        Assert.Empty(context.ToolInvocations);
        Assert.Contains(events, item => item.Kind == AgentEventKind.ToolExecutionStarted && item.ToolName == "blocking_tool");
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.ToolExecutionCompleted);
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.ToolExecutionFailed);
        Assert.Single(events, item => item.Kind == AgentEventKind.TaskCancelled);
    }

    [Fact]
    public async Task RunAsync_TaskTimeout_ReturnsFailedResult()
    {
        using var workspace = new TempDirectory();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Hang(started));

        var agent = CreateAgent(chat);
        var context = CreateContext(workspace.Path);
        context = new AgentExecutionContext
        {
            TaskId = context.TaskId,
            WorkspaceRoot = context.WorkspaceRoot,
            TaskTimeout = TimeSpan.FromMilliseconds(150),
        };
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.Failed, result.FinalState);
        Assert.Contains("exceeded", result.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(events, item => item.Kind == AgentEventKind.TaskFailed && item.IsError);
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.TaskCompleted);
    }

    [Fact]
    public async Task RunAsync_UnlimitedIterations_AppliesSafetyTimeoutWhenNoTaskTimeoutIsSet()
    {
        using var workspace = new TempDirectory();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Hang(started));
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance,
            unlimitedIterationsSafetyTimeout: TimeSpan.FromMilliseconds(150));
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-1",
            WorkspaceRoot = workspace.Path,
            MaxIterations = AppSettingsDefaults.UnlimitedAgentMaxIterations,
        };
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.Failed, result.FinalState);
        Assert.Contains("safety timeout", result.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(events, item => item.Kind == AgentEventKind.TaskFailed && item.IsError);
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.TaskCompleted);
    }

    [Fact]
    public async Task RunAsync_UnlimitedIterations_ExplicitTaskTimeoutOverridesSafetyTimeout()
    {
        using var workspace = new TempDirectory();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Hang(started));
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance,
            unlimitedIterationsSafetyTimeout: TimeSpan.FromMinutes(10));
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-1",
            WorkspaceRoot = workspace.Path,
            MaxIterations = AppSettingsDefaults.UnlimitedAgentMaxIterations,
            TaskTimeout = TimeSpan.FromMilliseconds(150),
        };
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.Failed, result.FinalState);
        Assert.Contains("exceeded", result.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("safety timeout", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AgentExecutionLoop_RejectsNonPositiveUnlimitedSafetyTimeout()
    {
        var chat = new ScriptedChatService();
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance,
            unlimitedIterationsSafetyTimeout: TimeSpan.Zero));
    }

    [Fact]
    public async Task RunAsync_TokenBudget_StopsBeforeStartingAnotherModelRequest()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "# Sample\nHello.\n");
        var chat = new ScriptedChatService();
        chat.Enqueue(StreamOf(
            ChatStreamEvent.ForToolCall(new ToolCall("call-1", "read_file", """{"path":"README.md"}""")),
            ChatStreamEvent.Completed("tool_calls", promptTokens: 60, completionTokens: 50)));
        chat.Enqueue(StreamOf(
            ChatStreamEvent.Delta("This second response must never be requested."),
            ChatStreamEvent.Completed("stop")));
        var agent = CreateAgent(chat);
        var context = new AgentExecutionContext
        {
            TaskId = "task-1",
            WorkspaceRoot = workspace.Path,
            MaxIterations = 10,
            MaxTotalTokens = 100,
            PermissionPolicy = AllowTools("read_file"),
        };
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.Failed, result.FinalState);
        Assert.Contains("Token budget", result.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, result.Iterations);
        Assert.Single(chat.Requests);
        Assert.Contains(events, item => item.Kind == AgentEventKind.TaskFailed && item.IsError);
        Assert.DoesNotContain(events, item => item.Kind == AgentEventKind.TaskCompleted);
    }

    [Fact]
    public async Task RunAsync_TokenBudget_AllowsFinalAnswerWhenBudgetIsReachedOnLastRequest()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "# Sample\nHello.\n");
        var chat = new ScriptedChatService();
        chat.Enqueue(StreamOf(
            ChatStreamEvent.Delta("The project is a sample."),
            ChatStreamEvent.Completed("stop", promptTokens: 70, completionTokens: 40)));
        var agent = CreateAgent(chat);
        var context = new AgentExecutionContext
        {
            TaskId = "task-1",
            WorkspaceRoot = workspace.Path,
            MaxIterations = 10,
            MaxTotalTokens = 100,
            PermissionPolicy = AllowTools("read_file"),
        };

        var result = await agent.RunAsync(CreateTask(), context);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(AgentState.Completed, result.FinalState);
        Assert.Equal("The project is a sample.", result.FinalResponse);
        Assert.Single(chat.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task RunAsync_NonPositiveTokenBudget_IsRejectedBeforeCallingTheModel(int maxTotalTokens)
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        var agent = CreateAgent(chat);
        var context = new AgentExecutionContext
        {
            TaskId = "task-1",
            WorkspaceRoot = workspace.Path,
            MaxTotalTokens = maxTotalTokens,
        };

        var result = await agent.RunAsync(CreateTask(), context);

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.Failed, result.FinalState);
        Assert.Contains("MaxTotalTokens", result.Error!, StringComparison.Ordinal);
        Assert.Empty(chat.Requests);
    }

    [Fact]
    public async Task RunAsync_InvalidWorkspaceOrTask_IsRejectedBeforeCallingTheModel()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        var agent = CreateAgent(chat);
        var missingWorkspace = Path.Combine(workspace.Path, "missing-folder");
        var context = new AgentExecutionContext
        {
            TaskId = "task-1",
            WorkspaceRoot = missingWorkspace,
        };
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.False(result.Succeeded);
        Assert.Equal(AgentState.Failed, result.FinalState);
        Assert.Equal(0, result.Iterations);
        Assert.Contains("does not exist", result.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(chat.Requests);
        Assert.Contains(events, item => item.Kind == AgentEventKind.TaskFailed && item.IsError);

        var emptyRequestChat = new ScriptedChatService();
        var emptyRequestAgent = CreateAgent(emptyRequestChat);
        var emptyResult = await emptyRequestAgent.RunAsync(
            CreateTask() with { UserRequest = "  " },
            CreateContext(workspace.Path));
        Assert.False(emptyResult.Succeeded);
        Assert.Empty(emptyRequestChat.Requests);
    }

    [Fact]
    public async Task RunAsync_ReasoningDeltasAreEmittedSeparatelyAndExcludedFromContentAndHistory()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "# Sample\nHello.\n");
        var chat = new ScriptedChatService();
        chat.Enqueue(StreamOf(
            ChatStreamEvent.Reasoning("I should inspect README first. "),
            ChatStreamEvent.Reasoning("Then answer."),
            ChatStreamEvent.Delta("Let me look."),
            ChatStreamEvent.ForToolCall(new ToolCall("call-1", "read_file", """{"path":"README.md"}""")),
            ChatStreamEvent.Completed("tool_calls")));
        chat.Enqueue(StreamOf(
            ChatStreamEvent.Reasoning("Now summarize the file."),
            ChatStreamEvent.Delta("The README greets the reader with Hello."),
            ChatStreamEvent.Completed("stop")));

        var skill = new MOSMOS.Models.Skill
        {
            Name = "concise",
            Description = "Keep answers short.",
            Instructions = "Prefer two sentences at most.",
        };
        var agent = CreateAgent(chat);
        var events = new List<AgentEvent>();

        var result = await agent.RunAsync(
            CreateTask() with { Skills = [skill] },
            CreateContext(workspace.Path),
            new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("The README greets the reader with Hello.", result.FinalResponse);
        Assert.DoesNotContain("inspect README", result.FinalResponse!, StringComparison.Ordinal);

        var reasoning = events.Where(item => item.Kind == AgentEventKind.ReasoningDelta).ToList();
        Assert.Equal(["I should inspect README first. ", "Then answer.", "Now summarize the file."], reasoning.Select(item => item.Text ?? string.Empty).ToArray());
        Assert.Equal([1, 1, 2], reasoning.Select(item => item.Iteration).ToArray());

        // The replayed assistant message with the tool call carries only visible text, never reasoning.
        var replayedAssistant = Assert.Single(
            chat.Requests[1].Messages,
            message => message.Role == ChatRole.Assistant && message.ToolCalls is { Count: > 0 });
        Assert.Equal("Let me look.", replayedAssistant.Content);
        Assert.DoesNotContain("inspect README", replayedAssistant.Content, StringComparison.Ordinal);

        // Selected skills are layered into the planner's system prompt for the first model request.
        var systemMessage = Assert.Single(chat.Requests[0].Messages, message => message.Role == ChatRole.System);
        Assert.Contains("### Skill: concise", systemMessage.Content, StringComparison.Ordinal);
        Assert.Contains("Prefer two sentences at most.", systemMessage.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_StreamedToolCallProgress_IsEmittedBeforeTheCompletedToolCall()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "# Sample\nHello.\n");
        var chat = new ScriptedChatService();
        chat.Enqueue(StreamOf(
            ChatStreamEvent.ToolCallDelta("call-1", "read_", string.Empty),
            ChatStreamEvent.ToolCallDelta("call-1", "read_file", "{\"path\":"),
            ChatStreamEvent.ToolCallDelta("call-1", "read_file", "\"README.md\"}"),
            ChatStreamEvent.ForToolCall(new ToolCall("call-1", "read_file", """{"path":"README.md"}""")),
            ChatStreamEvent.Completed("tool_calls")));
        chat.Enqueue(StreamOf(
            ChatStreamEvent.Delta("Read README.md."),
            ChatStreamEvent.Completed("stop")));
        var context = CreateContext(workspace.Path, policy: AllowTools("read_file"));
        var events = new List<AgentEvent>();

        var result = await CreateAgent(chat).RunAsync(CreateTask(), context, new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        var streaming = events.Where(item => item.Kind == AgentEventKind.ToolCallStreaming).ToList();
        Assert.Equal(3, streaming.Count);
        Assert.All(streaming, item => Assert.Equal("call-1", item.ToolCallId));
        Assert.Equal(["read_", "read_file", "read_file"], streaming.Select(item => item.ToolName ?? string.Empty).ToArray());
        Assert.Equal([string.Empty, "{\"path\":", "\"README.md\"}"],
            streaming.Select(item => item.ToolArguments ?? string.Empty).ToArray());

        var streamingIndex = events.FindIndex(item => item.Kind == AgentEventKind.ToolCallStreaming);
        var requestedIndex = events.FindIndex(item => item.Kind == AgentEventKind.ToolCallRequested);
        Assert.True(streamingIndex >= 0 && streamingIndex < requestedIndex);
        Assert.Contains(events, item => item.Kind == AgentEventKind.ToolExecutionCompleted && item.ToolName == "read_file");
    }

    [Fact]
    public async Task RunAsync_PromptProgress_IsForwardedBeforeTheResponseText()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        var progress = ChatStreamEvent.ForPromptProgress(1000, 0, 500, TimeSpan.FromSeconds(5));
        chat.Enqueue(StreamOf(
            progress,
            ChatStreamEvent.Delta("Hello."),
            ChatStreamEvent.Completed("stop", 1000, 2)));
        var events = new List<AgentEvent>();

        var result = await CreateAgent(chat).RunAsync(CreateTask(), CreateContext(workspace.Path), new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        var reported = Assert.Single(events, item => item.Kind == AgentEventKind.PromptProgress);
        Assert.Same(progress.PromptProgress, reported.PromptProgress);
        Assert.Equal("Processing prompt 50% · 5s left", reported.Text);
        var progressIndex = events.IndexOf(reported);
        var textIndex = events.FindIndex(item => item.Kind == AgentEventKind.TextDelta);
        Assert.True(progressIndex >= 0 && progressIndex < textIndex);
    }

    [Fact]
    public async Task RunAsync_ParallelReadOnlyToolCalls_RunConcurrentlyAndKeepCallOrder()
    {
        using var workspace = new TempDirectory();
        var state = new ConcurrencyState();
        var registry = new ToolRegistry(
            [
                new ControlledTool("read_file", state, delayMs: 60, waitForPeer: true),
                new ControlledTool("get_file_info", state, delayMs: 0, waitForPeer: true),
            ],
            NullLogger<ToolRegistry>.Instance);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(
            string.Empty,
            new ToolCall("call-a", "read_file", """{"path":"a"}"""),
            new ToolCall("call-b", "get_file_info", """{"path":"b"}""")));
        chat.Enqueue(AgentScripts.Reply("Both files were inspected and the task is complete."));
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await CreateAgent(chat, registry)
            .RunAsync(CreateTask(), context, new RecordingProgress(events))
            .WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, state.PeakConcurrency);
        Assert.Equal(2, result.ToolCallsExecuted);

        Assert.Equal(
            new[] { "call-a", "call-b" },
            events.Where(item => item.Kind == AgentEventKind.ToolCallRequested).Select(item => item.ToolCallId ?? string.Empty).ToArray());
        Assert.Equal(
            new[] { "call-a", "call-b" },
            events.Where(item => item.Kind == AgentEventKind.ToolExecutionStarted).Select(item => item.ToolCallId ?? string.Empty).ToArray());
        var completed = events.Where(item => item.Kind == AgentEventKind.ToolExecutionCompleted).ToArray();
        Assert.Equal(new[] { "call-a", "call-b" }, completed.Select(item => item.ToolCallId ?? string.Empty).ToArray());
        Assert.Equal(new[] { "result:call-a", "result:call-b" }, completed.Select(item => item.ToolResult!.Content).ToArray());
        Assert.Equal(new[] { "call-a", "call-b" }, context.ToolInvocations.Select(item => item.ToolCallId).ToArray());
        Assert.Contains(
            events,
            item => item.Kind == AgentEventKind.StateChanged
                && item.State == AgentState.ExecutingTool
                && item.Text is not null
                && item.Text.Contains("2 read-only tools in parallel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_MutatingToolCalls_RunSequentially()
    {
        using var workspace = new TempDirectory();
        var state = new ConcurrencyState();
        var registry = new ToolRegistry(
            [
                new ControlledTool("create_file", state, delayMs: 80),
                new ControlledTool("edit_file", state, delayMs: 80),
            ],
            NullLogger<ToolRegistry>.Instance);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(
            string.Empty,
            new ToolCall("call-a", "create_file", """{"path":"a"}"""),
            new ToolCall("call-b", "edit_file", """{"path":"b"}""")));
        chat.Enqueue(AgentScripts.Reply("Both files were updated and the task is complete."));
        var context = CreateContext(workspace.Path);
        var events = new List<AgentEvent>();

        var result = await CreateAgent(chat, registry)
            .RunAsync(CreateTask(), context, new RecordingProgress(events))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(1, state.PeakConcurrency);
        Assert.Equal(2, result.ToolCallsExecuted);
        var completed = events.Where(item => item.Kind == AgentEventKind.ToolExecutionCompleted).ToArray();
        Assert.Equal(new[] { "call-a", "call-b" }, completed.Select(item => item.ToolCallId ?? string.Empty).ToArray());
        Assert.DoesNotContain(
            events,
            item => item.Kind == AgentEventKind.StateChanged
                && item.Text is not null
                && item.Text.Contains("in parallel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_AttachedImages_AreSentOnTheInitialUserMessage()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("The screenshot shows a settings dialog."));
        var image = new ImageAttachment("image/png", "iVBORw0KGgo=", "assets/shot.png");
        var events = new List<AgentEvent>();

        var result = await CreateAgent(chat).RunAsync(
            CreateTask() with
            {
                UserRequest = "What is shown in this image?",
                Images = [image],
            },
            CreateContext(workspace.Path),
            new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("The screenshot shows a settings dialog.", result.FinalResponse);
        var request = Assert.Single(chat.Requests);
        var userMessage = Assert.Single(request.Messages, message => message.Role == ChatRole.User);
        Assert.Equal("What is shown in this image?", userMessage.Content);
        var attachment = Assert.Single(userMessage.Images!);
        Assert.Equal(image, attachment);
    }

    [Fact]
    public void PlannerRule_TreatsEmptyTrailingColonAndWorkIntentAsIncomplete()
    {
        var planner = new DefaultAgentPlanner();

        Assert.Equal(AgentDecision.Continue, planner.DecideAfterModelResponse(Context(" ")).Decision);
        Assert.Equal(AgentDecision.Continue, planner.DecideAfterModelResponse(Context("Here is the plan:")).Decision);
        Assert.Equal(AgentDecision.Continue, planner.DecideAfterModelResponse(Context("I will inspect the files next.")).Decision);
        Assert.Equal(AgentDecision.Complete, planner.DecideAfterModelResponse(Context("The project has three projects and one test project.")).Decision);
    }

    private static AgentPlanningContext Context(string assistantText) => new()
    {
        UserRequest = "Explore my project.",
        AssistantText = assistantText,
        Iteration = 1,
        MaxIterations = 10,
    };

    private static Func<ChatRequest, CancellationToken, IAsyncEnumerable<ChatStreamEvent>> StreamOf(params ChatStreamEvent[] events) =>
        (_, _) => YieldAsync(events);

    private static async IAsyncEnumerable<ChatStreamEvent> YieldAsync(IEnumerable<ChatStreamEvent> events)
    {
        await Task.Yield();
        foreach (var item in events)
        {
            yield return item;
        }
    }

    private static IAgent CreateAgent(ScriptedChatService chat, IToolDispatcher? dispatcher = null)
    {
        var loop = new AgentExecutionLoop(
            chat,
            dispatcher ?? ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance);
        return new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
    }

    private static AgentTask CreateTask() => new()
    {
        TaskId = "task-1",
        UserRequest = "Explore my project and tell me how it is structured.",
        ProviderId = "ollama-local",
        ModelId = "test-model",
        Temperature = 0.2,
    };

    private static AgentExecutionContext CreateContext(
        string workspaceRoot,
        int maxIterations = 10,
        int? contextWindowTokens = null,
        ToolPermissionPolicy? policy = null,
        bool compactionModelSummaries = true) => new()
    {
        TaskId = "task-1",
        WorkspaceRoot = workspaceRoot,
        MaxIterations = maxIterations,
        ContextWindowTokens = contextWindowTokens,
        PermissionPolicy = policy,
        CompactionModelSummaries = compactionModelSummaries,
    };

    private static ToolPermissionPolicy AllowTools(params string[] names) => new()
    {
        ProtectedPaths = AppSettingsDefaults.CreateDefaultProtectedPaths(),
        Rules = names.Select(name => new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = name }).ToArray(),
    };

    private sealed class LargeOutputTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "large_output",
            Description = "Returns a large deterministic output for compaction tests.",
            ParametersSchemaJson = """{"type":"object","properties":{"path":{"type":"string"}},"additionalProperties":false}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(ToolResult.Ok($"Output for {invocation.Call.ArgumentsJson}:\n" + new string('z', 20_000)));
    }

    private sealed class StreamingTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "streaming_tool",
            Description = "Reports streamed process output lines while running.",
            ParametersSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
        {
            invocation.Context.ReportOutputProgress?.Invoke("first line");
            invocation.Context.ReportOutputProgress?.Invoke("second line");
            return Task.FromResult(ToolResult.Ok("done"));
        }
    }

    private sealed class FailOnceTool : ITool
    {
        private int _calls;

        public FailOnceTool(string name)
        {
            Name = name;
            Definition = new ToolDefinition
            {
                Name = name,
                Description = $"Fails the first call and succeeds afterwards ({name}).",
                ParametersSchemaJson = """{"type":"object","properties":{"path":{"type":"string"}},"additionalProperties":false}""",
            };
        }

        public string Name { get; }

        public ToolDefinition Definition { get; }

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            return Task.FromResult(call == 1
                ? ToolResult.Fail("not_found", "The file has not been created yet.")
                : ToolResult.Ok("found after edit"));
        }
    }

    private sealed class ConcurrencyState
    {
        private readonly TaskCompletionSource _peerArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _peak;

        public int PeakConcurrency => Volatile.Read(ref _peak);

        public async Task EnterAsync(bool waitForPeer, CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref _active);
            while (true)
            {
                var current = Volatile.Read(ref _peak);
                if (current >= active || Interlocked.CompareExchange(ref _peak, active, current) == current)
                {
                    break;
                }
            }

            if (active >= 2)
            {
                _peerArrived.TrySetResult();
            }

            if (!waitForPeer)
            {
                return;
            }

            try
            {
                await _peerArrived.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Sequential execution: the peer never arrives. Finish so the peak-concurrency assertion reports it.
            }
        }

        public void Exit() => Interlocked.Decrement(ref _active);
    }

    private sealed class ControlledTool(string name, ConcurrencyState state, int delayMs, bool waitForPeer = false) : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = name,
            Description = $"Controlled test tool {name}.",
            ParametersSchemaJson = """{"type":"object","properties":{"path":{"type":"string"}},"additionalProperties":false}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
        {
            await state.EnterAsync(waitForPeer, cancellationToken).ConfigureAwait(false);
            try
            {
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                }

                return ToolResult.Ok($"result:{invocation.Call.Id}");
            }
            finally
            {
                state.Exit();
            }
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
