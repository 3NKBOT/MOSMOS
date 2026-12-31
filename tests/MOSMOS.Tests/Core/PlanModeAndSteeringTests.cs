using Microsoft.Extensions.Logging.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tests.Tools;

namespace MOSMOS.Tests.Core;

public sealed class PlanModeAndSteeringTests
{
    [Fact]
    public void AgentToolPolicy_KeepsOnlyReadOnlyInspectionAndPlanTools()
    {
        var tools = new[] { "read_file", "edit_file", "create_file", "delete_file", "run_command", "update_task_plan", "search_web" }
            .Select(name => new ToolDefinition { Name = name, Description = name, ParametersSchemaJson = "{}" })
            .ToArray();

        var filtered = AgentToolPolicy.FilterForPlanMode(tools);

        Assert.Equal(["read_file", "update_task_plan", "search_web"], filtered.Select(tool => tool.Name).ToArray());
        Assert.True(AgentToolPolicy.IsPlanSafe("  READ_FILE "));
        Assert.False(AgentToolPolicy.IsPlanSafe("write_file"));
        Assert.False(AgentToolPolicy.IsPlanSafe("run_tests"));
        Assert.False(AgentToolPolicy.IsPlanSafe(""));
        Assert.False(AgentToolPolicy.IsPlanSafe(null));
    }

    [Fact]
    public void DefaultAgentPlanner_AddsPlanModeInstructionsOnlyWhenPlanOnly()
    {
        var planner = new DefaultAgentPlanner();
        var task = new AgentTask { TaskId = "t", UserRequest = "Plan the refactor.", ProviderId = "p", ModelId = "m" };

        var planPrompt = planner.BuildSystemPrompt(task, new AgentExecutionContext
        {
            TaskId = "t",
            WorkspaceRoot = Path.GetTempPath(),
            PlanOnly = true,
        });
        var normalPrompt = planner.BuildSystemPrompt(task, new AgentExecutionContext
        {
            TaskId = "t",
            WorkspaceRoot = Path.GetTempPath(),
        });

        Assert.Contains("PLAN MODE IS ACTIVE", planPrompt, StringComparison.Ordinal);
        Assert.Contains("read-only tools", planPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("PLAN MODE IS ACTIVE", normalPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultAgentPlanner_GeneralChatPlanMode_DescribesReadOnlyGeneralTools()
    {
        var planner = new DefaultAgentPlanner();
        var task = new AgentTask { TaskId = "t", UserRequest = "Plan how to research this.", ProviderId = "p", ModelId = "m" };

        var prompt = planner.BuildSystemPrompt(task, new AgentExecutionContext
        {
            TaskId = "t",
            WorkspaceRoot = Path.GetTempPath(),
            GeneralChat = true,
            PlanOnly = true,
        });

        Assert.Contains("No project workspace is connected", prompt, StringComparison.Ordinal);
        Assert.Contains("PLAN MODE IS ACTIVE", prompt, StringComparison.Ordinal);
        Assert.Contains("web search", prompt, StringComparison.Ordinal);
        Assert.Contains("Research enough", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("files likely to change", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("drive it", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_PlanMode_RejectsEditingToolAndLeavesWorkspaceUntouched()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "Keep me.");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "create_file",
            """{"path":"NewFile.cs","content":"public class NewFile { }"}""")));
        chat.Enqueue(AgentScripts.Reply("The create_file call failed because plan mode is read-only, as expected. Plan: inspect README.md, then add NewFile.cs in a later non-plan run."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-plan",
            WorkspaceRoot = host.WorkspaceRoot,
            PlanOnly = true,
        };

        var result = await agent.RunAsync(new AgentTask
        {
            TaskId = "task-plan",
            UserRequest = "Plan how to add NewFile.cs.",
            ProviderId = "p",
            ModelId = "m",
        }, context);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(File.Exists(host.WorkspacePath("NewFile.cs")));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
        var rejected = Assert.Single(context.ToolInvocations);
        Assert.Equal("create_file", rejected.ToolName);
        Assert.False(rejected.Result.Success);
        Assert.Equal("plan_mode_restricted", rejected.Result.ErrorCode);
        var announcedTools = Assert.IsAssignableFrom<IReadOnlyList<ToolDefinition>>(chat.Requests[0].Tools);
        Assert.DoesNotContain(announcedTools, tool => tool.Name == "create_file");
        Assert.Contains(announcedTools, tool => tool.Name == "read_file");
        Assert.Contains("PLAN MODE IS ACTIVE", chat.Requests[0].Messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_PlanMode_AllowsReadOnlyTools()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "Plan evidence.");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "read_file", """{"path":"README.md"}""")));
        chat.Enqueue(AgentScripts.Reply("Plan: README.md currently holds the project notes."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-plan",
            WorkspaceRoot = host.WorkspaceRoot,
            PlanOnly = true,
        };

        var result = await agent.RunAsync(new AgentTask
        {
            TaskId = "task-plan",
            UserRequest = "Plan based on README.md.",
            ProviderId = "p",
            ModelId = "m",
        }, context);

        Assert.True(result.Succeeded, result.Error);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.Equal("read_file", invocation.ToolName);
        Assert.True(invocation.Result.Success, invocation.Result.ErrorMessage);
        Assert.Contains("Plan evidence.", invocation.Result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentExecutionContext_EnqueueSteering_IgnoresBlankMessages()
    {
        var context = new AgentExecutionContext { TaskId = "t", WorkspaceRoot = Path.GetTempPath() };

        Assert.False(context.EnqueueSteering(null));
        Assert.False(context.EnqueueSteering("   "));
        Assert.True(context.EnqueueSteering("  Focus on tests  "));
        Assert.Equal(1, context.PendingSteeringCount);
        Assert.True(context.TryDequeueSteering(out var message));
        Assert.Equal("Focus on tests", message);
        Assert.Equal(0, context.PendingSteeringCount);
        Assert.False(context.TryDequeueSteering(out _));
    }

    [Fact]
    public async Task RunAsync_SteeringQueuedDuringToolRun_IsInjectedBeforeNextModelRequest()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "list_files", """{"path":"."}""")));
        chat.Enqueue(AgentScripts.Reply("Done listing."));
        var loop = new AgentExecutionLoop(chat, ToolFrameworkTests.CreateRegistry(), new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext { TaskId = "task-steer", WorkspaceRoot = workspace.Path };
        var events = new List<AgentEvent>();
        var progress = new ActionProgress(agentEvent =>
        {
            lock (events)
            {
                events.Add(agentEvent);
            }

            if (agentEvent.Kind == AgentEventKind.ToolCallRequested)
            {
                context.EnqueueSteering("Keep the final answer short.");
            }
        });

        var result = await agent.RunAsync(new AgentTask
        {
            TaskId = "task-steer",
            UserRequest = "List the workspace.",
            ProviderId = "p",
            ModelId = "m",
        }, context, progress);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, chat.Requests.Count);
        Assert.Equal(0, context.PendingSteeringCount);
        var applied = Assert.Single(events, item => item.Kind == AgentEventKind.SteeringApplied);
        Assert.Equal(2, applied.Iteration);
        Assert.Equal("Keep the final answer short.", applied.Text);
        Assert.Contains(context.ToolInvocations, item => item.ToolName == "list_files" && item.Result.Success);
        Assert.DoesNotContain(chat.Requests[0].Messages, message => message.Content == "Keep the final answer short.");
        Assert.Contains(chat.Requests[1].Messages, message =>
            message.Role == ChatRole.User && message.Content == "Keep the final answer short.");
        Assert.Contains(context.Messages, message =>
            message.Role == ChatRole.User && message.Content == "Keep the final answer short.");
    }

    private sealed class ActionProgress(Action<AgentEvent> onReport) : IProgress<AgentEvent>
    {
        public void Report(AgentEvent value) => onReport(value);
    }
}
