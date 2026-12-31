using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Tests.Core;

public sealed class TaskTodoListTests
{
    [Fact]
    public void TaskPlanRules_Validate_EnforcesOneStepAtATime()
    {
        Assert.Null(TaskPlanRules.Validate(
            [new TaskPlanStep("Inspect files", "in_progress"), new TaskPlanStep("Edit file", "pending")],
            previous: null));

        var oneStep = TaskPlanRules.Validate([new TaskPlanStep("Only step", "in_progress")], null);
        Assert.Contains("2 to 12", oneStep, StringComparison.Ordinal);

        var tooMany = TaskPlanRules.Validate(
            Enumerable.Range(1, TaskPlanRules.MaximumSteps + 1).Select(index => new TaskPlanStep($"Step {index}", "pending")).ToArray(),
            null);
        Assert.NotNull(tooMany);

        var twoInProgress = TaskPlanRules.Validate(
            [new TaskPlanStep("A", "in_progress"), new TaskPlanStep("B", "in_progress"), new TaskPlanStep("C", "pending")],
            null);
        Assert.Contains("one step", twoInProgress, StringComparison.OrdinalIgnoreCase);

        var noInProgress = TaskPlanRules.Validate(
            [new TaskPlanStep("A", "completed"), new TaskPlanStep("B", "pending")],
            [new TaskPlanStep("A", "in_progress"), new TaskPlanStep("B", "pending")]);
        Assert.Contains("in_progress", noInProgress, StringComparison.Ordinal);

        var allCompletedOnFirstPlan = TaskPlanRules.Validate(
            [new TaskPlanStep("A", "completed"), new TaskPlanStep("B", "completed")],
            previous: null);
        Assert.Contains("Start with the first step", allCompletedOnFirstPlan, StringComparison.Ordinal);

        var completedPrevious = new[] { new TaskPlanStep("A", "completed"), new TaskPlanStep("B", "in_progress") };
        Assert.Null(TaskPlanRules.Validate(
            [new TaskPlanStep("A", "completed"), new TaskPlanStep("B", "completed")],
            completedPrevious));

        var reopened = TaskPlanRules.Validate(
            [new TaskPlanStep("A", "in_progress"), new TaskPlanStep("B", "pending")],
            completedPrevious);
        Assert.Contains("already completed", reopened, StringComparison.Ordinal);
    }

    [Fact]
    public void TaskPlanRules_ParseAndClassifySteps()
    {
        Assert.True(TaskPlanRules.TryParseSteps(
            """{"steps":[{"text":" Inspect ","status":"in_progress"},{"text":"Edit","status":"pending"}]}""",
            out var steps));
        Assert.Equal("Inspect", steps[0].Text);
        Assert.Equal("pending", steps[1].Status);
        Assert.True(TaskPlanRules.IsRealPlan(steps));
        Assert.False(TaskPlanRules.IsFinished(steps));

        Assert.False(TaskPlanRules.TryParseSteps("not json", out _));
        Assert.False(TaskPlanRules.TryParseSteps("""{"steps":[{"text":"x"}]}""", out _));
        Assert.False(TaskPlanRules.IsRealPlan([new TaskPlanStep("Complete the requested task", "in_progress")]));
        Assert.True(TaskPlanRules.IsFinished(
            [new TaskPlanStep("A", "completed"), new TaskPlanStep("B", "completed")]));
    }

    [Fact]
    public void DefaultAgentPlanner_RequiresTodoListPromptOnlyInBuildMode()
    {
        var planner = new DefaultAgentPlanner();
        var task = new AgentTask { TaskId = "t", UserRequest = "Add a feature.", ProviderId = "p", ModelId = "m" };

        var buildPrompt = planner.BuildSystemPrompt(task, new AgentExecutionContext
        {
            TaskId = "t",
            WorkspaceRoot = Path.GetTempPath(),
        });
        var planPrompt = planner.BuildSystemPrompt(task, new AgentExecutionContext
        {
            TaskId = "t",
            WorkspaceRoot = Path.GetTempPath(),
            PlanOnly = true,
        });
        var generalPrompt = planner.BuildSystemPrompt(task, new AgentExecutionContext
        {
            TaskId = "t",
            WorkspaceRoot = Path.GetTempPath(),
            GeneralChat = true,
        });

        Assert.Contains("TODO LIST FIRST", buildPrompt, StringComparison.Ordinal);
        Assert.Contains("Work on one step at a time", buildPrompt, StringComparison.Ordinal);
        Assert.Contains("never finish with steps unfinished", buildPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("TODO LIST FIRST", planPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("TODO LIST FIRST", generalPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_BuildMode_RequiresTodoListAndGatesCompletion()
    {
        var todoTool = new FakeTodoTool();
        using var host = new EditingTestHost(services => services.AddSingleton<ITool>(todoTool));
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("edit-before-plan", "create_file",
            """{"path":"New.cs","content":"public class New { }"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("plan-1", "update_task_plan",
            """{"steps":[{"text":"Create New.cs","status":"in_progress"},{"text":"Report result","status":"pending"}]}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("edit-1", "create_file",
            """{"path":"New.cs","content":"public class New { }"}""")));
        chat.Enqueue(AgentScripts.Reply("Done."));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("plan-2", "update_task_plan",
            """{"steps":[{"text":"Create New.cs","status":"completed"},{"text":"Report result","status":"in_progress"}]}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("plan-3", "update_task_plan",
            """{"steps":[{"text":"Create New.cs","status":"completed"},{"text":"Report result","status":"completed"}]}""")));
        chat.Enqueue(AgentScripts.Reply("Created New.cs."));
        var events = new List<AgentEvent>();
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext { TaskId = "todo", WorkspaceRoot = host.WorkspaceRoot, SessionId = "chat-1" };

        var result = await agent.RunAsync(
            new AgentTask { UserRequest = "Create New.cs", ProviderId = "p", ModelId = "m" },
            context,
            new RecordingProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.True(File.Exists(host.WorkspacePath("New.cs")));
        var rejected = Assert.Single(context.ToolInvocations, record => record.ToolCallId == "edit-before-plan");
        Assert.False(rejected.Result.Success);
        Assert.Equal("plan_required", rejected.Result.ErrorCode);
        Assert.All(context.ToolInvocations.Where(record => record.ToolName == "create_file" && record.ToolCallId == "edit-1"),
            record => Assert.True(record.Result.Success, record.Result.ErrorMessage));
        Assert.True(todoTool.Executions >= 3);

        var planEvents = events.Where(agentEvent => agentEvent.Kind == AgentEventKind.ProjectPlanUpdated).ToArray();
        Assert.Contains(planEvents, agentEvent => agentEvent.Text!.Contains("▶ Create New.cs", StringComparison.Ordinal));
        Assert.Contains(planEvents, agentEvent => agentEvent.Text!.Contains("✓ Report result", StringComparison.Ordinal));

        Assert.Contains(chat.Requests, request =>
            request.Messages.Any(message => message.Role == ChatRole.User && message.Content!.Contains("TODO LIST REQUIRED", StringComparison.Ordinal)));
        Assert.Contains(chat.Requests, request =>
            request.Messages.Any(message => message.Role == ChatRole.User && message.Content!.Contains("Todo progress: 0/2 steps completed. Work only on step 1 of 2", StringComparison.Ordinal)));
        Assert.Contains(chat.Requests, request =>
            request.Messages.Any(message => message.Role == ChatRole.User && message.Content!.Contains("Your todo list still has unfinished steps", StringComparison.Ordinal)));
        Assert.Contains(chat.Requests, request =>
            request.Messages.Any(message => message.Role == ChatRole.User && message.Content!.Contains("Todo progress: 1/2 steps completed. Work only on step 2 of 2", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task RunAsync_WithPlanSteering_LargeReadResultSurvivesCompaction()
    {
        var todoTool = new FakeTodoTool();
        using var host = new EditingTestHost(services => services.AddSingleton<ITool>(todoTool));
        await File.WriteAllTextAsync(host.WorkspacePath("Big.cs"),
            "// BIG_FILE_MARKER\n" + string.Join('\n', Enumerable.Range(1, 380).Select(index =>
                $"line {index}: public static int Value{index} => {index}; // padding padding padding padding")));
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("plan-1", "update_task_plan",
            """{"steps":[{"text":"Read Big.cs","status":"in_progress"},{"text":"Report result","status":"pending"}]}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("read-1", "read_file", """{"path":"Big.cs"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("plan-2", "update_task_plan",
            """{"steps":[{"text":"Read Big.cs","status":"completed"},{"text":"Report result","status":"in_progress"}]}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("plan-3", "update_task_plan",
            """{"steps":[{"text":"Read Big.cs","status":"completed"},{"text":"Report result","status":"completed"}]}""")));
        chat.Enqueue(AgentScripts.Reply("Read Big.cs and finished."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "todo-compact",
            WorkspaceRoot = host.WorkspaceRoot,
            SessionId = "chat-compact",
            ContextWindowTokens = 16000,
            CompactionTriggerPercent = 50,
            CompactionTargetPercent = 60,
            CompactionModelSummaries = false,
        };

        var result = await new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance).RunAsync(
            new AgentTask { UserRequest = "Read Big.cs and report.", ProviderId = "p", ModelId = "m" },
            context);

        Assert.True(result.Succeeded, result.Error);
        var requests = chat.Requests.ToList();
        var afterRead = requests.FindIndex(request =>
            request.Messages.Any(message => message.ToolCalls?.Any(call => call.Id == "read-1") == true));
        Assert.True(afterRead >= 0);
        var next = requests[afterRead].Messages;
        var readResult = Assert.Single(next, message =>
            message.Role == ChatRole.Tool && message.ToolName == "read_file" && message.Content!.Contains("BIG_FILE_MARKER", StringComparison.Ordinal));
        Assert.Contains("File: Big.cs", readResult.Content, StringComparison.Ordinal);
        Assert.Contains(next, message =>
            message.Role == ChatRole.User && message.Content!.Contains("Todo progress: 0/2 steps completed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_GeneralChat_DoesNotRequireTodoList()
    {
        var todoTool = new FakeTodoTool();
        var observationTool = new FakeObservationTool();
        using var host = new EditingTestHost(services =>
        {
            services.AddSingleton<ITool>(todoTool);
            services.AddSingleton<ITool>(observationTool);
        });
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("observe-1", "list_windows", "{}")));
        chat.Enqueue(AgentScripts.Reply("All windows were listed."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "general",
            WorkspaceRoot = host.WorkspaceRoot,
            GeneralChat = true,
        };

        var result = await new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance).RunAsync(
            new AgentTask { UserRequest = "List the open windows.", ProviderId = "p", ModelId = "m" },
            context);

        Assert.True(result.Succeeded, result.Error);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.Equal("list_windows", invocation.ToolName);
        Assert.True(invocation.Result.Success, invocation.Result.ErrorMessage);
        Assert.DoesNotContain(chat.Requests, request =>
            request.Messages.Any(message => message.Content?.Contains("TODO LIST REQUIRED", StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task RunAsync_PlanMode_DoesNotRequireTodoList()
    {
        var todoTool = new FakeTodoTool();
        using var host = new EditingTestHost(services => services.AddSingleton<ITool>(todoTool));
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "Plan evidence.");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("read-1", "read_file", """{"path":"README.md"}""")));
        chat.Enqueue(AgentScripts.Reply("Plan: README.md holds the project notes."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "plan",
            WorkspaceRoot = host.WorkspaceRoot,
            PlanOnly = true,
        };

        var result = await new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance).RunAsync(
            new AgentTask { UserRequest = "Plan based on README.md.", ProviderId = "p", ModelId = "m" },
            context);

        Assert.True(result.Succeeded, result.Error);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.Equal("read_file", invocation.ToolName);
        Assert.True(invocation.Result.Success, invocation.Result.ErrorMessage);
        Assert.Equal(0, todoTool.Executions);
    }

    private sealed class FakeTodoTool : ITool
    {
        private IReadOnlyList<TaskPlanStep> _steps = [];

        public int Executions { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "update_task_plan",
            Description = "Fake todo list tool for loop tests.",
            ParametersSchemaJson = """{"type":"object","properties":{"steps":{"type":"array"}},"required":["steps"],"additionalProperties":false}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) =>
            TaskPlanRules.TryParseSteps(argumentsJson, out _)
                ? ToolArgumentValidationResult.Valid
                : ToolArgumentValidationResult.Invalid("Provide 2 to 12 steps.");

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
        {
            Executions++;
            if (!TaskPlanRules.TryParseSteps(invocation.Call.ArgumentsJson, out var steps))
            {
                return Task.FromResult(ToolResult.Fail("invalid_task_plan", "Provide 2 to 12 steps."));
            }

            var error = TaskPlanRules.Validate(steps, _steps);
            if (error is not null)
            {
                return Task.FromResult(ToolResult.Fail("invalid_task_plan", error));
            }

            _steps = steps;
            var text = "Fake goal · in_progress\n" + string.Join("\n", steps.Select(step =>
                $"{(step.Status == "completed" ? "✓" : step.Status == "in_progress" ? "▶" : "○")} {step.Text}"));
            return Task.FromResult(ToolResult.Ok(text, "Task checklist saved."));
        }
    }

    private sealed class FakeObservationTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "list_windows",
            Description = "Fake desktop observation tool for loop tests.",
            ParametersSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(ToolResult.Ok("[]", "[]"));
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
