using MOSMOS.Core.Agents;

namespace MOSMOS.Tests.Core;

public sealed class AgentOperationTests
{
    [Theory]
    [InlineData("read_file", AgentOperation.Reading)]
    [InlineData("read_symbol", AgentOperation.Reading)]
    [InlineData("list_files", AgentOperation.Listing)]
    [InlineData("get_project_structure", AgentOperation.Listing)]
    [InlineData("search_files", AgentOperation.Searching)]
    [InlineData("find_definition", AgentOperation.Searching)]
    [InlineData("edit_file", AgentOperation.Editing)]
    [InlineData("replace_text", AgentOperation.Editing)]
    [InlineData("create_file", AgentOperation.Creating)]
    [InlineData("write_file", AgentOperation.Creating)]
    [InlineData("delete_file", AgentOperation.Deleting)]
    [InlineData("run_command", AgentOperation.RunningCommand)]
    [InlineData("run_tests", AgentOperation.RunningTests)]
    [InlineData("build_project", AgentOperation.Building)]
    [InlineData("delegate_subagents", AgentOperation.Delegating)]
    [InlineData("search_web", AgentOperation.SearchingWeb)]
    [InlineData("read_webpage", AgentOperation.ReadingWeb)]
    [InlineData("capture_screen", AgentOperation.ViewingScreen)]
    [InlineData("screenshot", AgentOperation.ViewingScreen)]
    [InlineData("list_windows", AgentOperation.ViewingScreen)]
    [InlineData("get_ui_tree", AgentOperation.ViewingScreen)]
    [InlineData("activate_window", AgentOperation.ControllingDesktop)]
    [InlineData("mouse_click", AgentOperation.ControllingDesktop)]
    [InlineData("click", AgentOperation.ControllingDesktop)]
    [InlineData("type_text", AgentOperation.ControllingDesktop)]
    [InlineData("key_press", AgentOperation.ControllingDesktop)]
    [InlineData("update_task_plan", AgentOperation.Planning)]
    [InlineData("ask_user", AgentOperation.AskingUser)]
    [InlineData("question", AgentOperation.AskingUser)]
    [InlineData("unknown_tool", AgentOperation.Tool)]
    [InlineData("", AgentOperation.Tool)]
    [InlineData(null, AgentOperation.Tool)]
    [InlineData("  READ_FILE  ", AgentOperation.Reading)]
    public void ForToolName_ClassifiesToolsAndFallsBackToTool(string? toolName, AgentOperation expected)
    {
        Assert.Equal(expected, AgentOperationResolver.ForToolName(toolName));
    }

    [Theory]
    [InlineData(AgentEventKind.TaskStarted, AgentOperation.Planning)]
    [InlineData(AgentEventKind.IterationStarted, AgentOperation.Thinking)]
    [InlineData(AgentEventKind.ModelRequestStarted, AgentOperation.Thinking)]
    [InlineData(AgentEventKind.PromptProgress, AgentOperation.Thinking)]
    [InlineData(AgentEventKind.ReasoningDelta, AgentOperation.Thinking)]
    [InlineData(AgentEventKind.TextDelta, AgentOperation.Responding)]
    [InlineData(AgentEventKind.ModelResponseReceived, AgentOperation.Planning)]
    [InlineData(AgentEventKind.ContextCompacted, AgentOperation.Compacting)]
    [InlineData(AgentEventKind.SteeringApplied, AgentOperation.Thinking)]
    [InlineData(AgentEventKind.SubagentProgress, AgentOperation.Delegating)]
    [InlineData(AgentEventKind.ContinuationRequested, AgentOperation.Retrying)]
    [InlineData(AgentEventKind.ChangesVerified, AgentOperation.Reviewing)]
    [InlineData(AgentEventKind.ChangeVerificationFailed, AgentOperation.Reviewing)]
    [InlineData(AgentEventKind.ToolExecutionCompleted, AgentOperation.Reviewing)]
    [InlineData(AgentEventKind.ToolExecutionFailed, AgentOperation.Reviewing)]
    [InlineData(AgentEventKind.TaskCompleted, null)]
    [InlineData(AgentEventKind.TaskFailed, null)]
    [InlineData(AgentEventKind.TaskCancelled, null)]
    [InlineData(AgentEventKind.ProjectPlanUpdated, null)]
    public void ForEvent_MapsLifecycleEventsToOperations(AgentEventKind kind, AgentOperation? expected)
    {
        var agentEvent = new AgentEvent { Kind = kind };

        Assert.Equal(expected, AgentOperationResolver.ForEvent(agentEvent));
    }

    [Theory]
    [InlineData(AgentEventKind.ToolCallRequested, "edit_file", AgentOperation.Editing)]
    [InlineData(AgentEventKind.ToolExecutionStarted, "run_tests", AgentOperation.RunningTests)]
    [InlineData(AgentEventKind.ToolExecutionStarted, "build_project", AgentOperation.Building)]
    [InlineData(AgentEventKind.ToolExecutionStarted, "run_command", AgentOperation.RunningCommand)]
    [InlineData(AgentEventKind.ToolOutput, "run_command", AgentOperation.RunningCommand)]
    [InlineData(AgentEventKind.ToolOutput, "build_project", AgentOperation.Building)]
    [InlineData(AgentEventKind.ToolCallRequested, "delegate_subagents", AgentOperation.Delegating)]
    [InlineData(AgentEventKind.ToolCallRequested, "read_file", AgentOperation.Reading)]
    public void ForEvent_ToolEventsUseTheToolName(AgentEventKind kind, string toolName, AgentOperation expected)
    {
        var agentEvent = new AgentEvent { Kind = kind, ToolName = toolName };

        Assert.Equal(expected, AgentOperationResolver.ForEvent(agentEvent));
    }

    [Theory]
    [InlineData(AgentState.WaitingForModel, AgentOperation.Thinking)]
    [InlineData(AgentState.ExecutingTool, AgentOperation.Tool)]
    [InlineData(AgentState.Running, AgentOperation.Planning)]
    [InlineData(AgentState.Completed, null)]
    [InlineData(AgentState.Failed, null)]
    [InlineData(AgentState.Cancelled, null)]
    public void ForEvent_StateChangedReflectsTheAgentState(AgentState state, AgentOperation? expected)
    {
        var agentEvent = new AgentEvent { Kind = AgentEventKind.StateChanged, State = state };

        Assert.Equal(expected, AgentOperationResolver.ForEvent(agentEvent));
    }

    [Fact]
    public void ForEvent_NullEvent_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => AgentOperationResolver.ForEvent(null!));
    }

    [Fact]
    public void Label_ReturnsNonEmptyCaptionForEveryOperation()
    {
        foreach (var operation in Enum.GetValues<AgentOperation>())
        {
            var label = AgentOperationResolver.Label(operation);
            Assert.False(string.IsNullOrWhiteSpace(label), $"Operation {operation} has no label.");
        }
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(-50, "0")]
    [InlineData(850, "850")]
    [InlineData(4_200, "4.2k")]
    [InlineData(85_000, "85k")]
    [InlineData(129_600, "129.6k")]
    [InlineData(1_250_000, "1.3m")]
    [InlineData(2_000_000, "2m")]
    public void TokenLengthFormatter_FormatsCompactContextLength(long tokens, string expected)
    {
        Assert.Equal(expected, TokenLengthFormatter.FormatCompact(tokens));
    }
}
