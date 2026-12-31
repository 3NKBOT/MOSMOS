namespace MOSMOS.Core.Agents;

/// <summary>
/// The concrete activity the assistant is performing right now. Drives the operation-aware loading indicator so the
/// chat shows what is happening (reading, searching, editing, running a command, and so on) instead of one generic spinner.
/// </summary>
public enum AgentOperation
{
    Thinking,
    Planning,
    Responding,
    Reading,
    Listing,
    Searching,
    Editing,
    Creating,
    Deleting,
    RunningCommand,
    RunningTests,
    Building,
    Delegating,
    SearchingWeb,
    ReadingWeb,
    ViewingScreen,
    ControllingDesktop,
    Reviewing,
    Compacting,
    Retrying,
    Waiting,
    AskingUser,
    Tool,
}

/// <summary>
/// Pure mapping from agent events and tool names to an <see cref="AgentOperation"/>. Kept in Core so the classification
/// can be unit tested without WPF; the desktop only supplies the matching glyph and animation.
/// </summary>
public static class AgentOperationResolver
{
    /// <summary>Classifies a tool by its registry name. Unknown or custom tools fall back to <see cref="AgentOperation.Tool"/>.</summary>
    public static AgentOperation ForToolName(string? toolName)
    {
        var normalized = (toolName ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "read_file" or "read_symbol" => AgentOperation.Reading,
            "list_files" or "get_project_structure" or "get_file_info" => AgentOperation.Listing,
            "search_files" or "find_definition" or "find_references" or "code_diagnostics" => AgentOperation.Searching,
            "create_file" or "write_file" => AgentOperation.Creating,
            "edit_file" or "replace_text" or "apply_patch" => AgentOperation.Editing,
            "delete_file" => AgentOperation.Deleting,
            "run_command" or "shell" or "job_start" or "job_output" or "job_stop" => AgentOperation.RunningCommand,
            "run_tests" or "test" => AgentOperation.RunningTests,
            "build_project" or "build" => AgentOperation.Building,
            "delegate_subagents" or "subagent" => AgentOperation.Delegating,
            "search_web" or "web_search" => AgentOperation.SearchingWeb,
            "read_webpage" or "fetch_url" => AgentOperation.ReadingWeb,
            "capture_screen" or "screenshot" or "list_windows" or "get_ui_tree" => AgentOperation.ViewingScreen,
            "activate_window" or "mouse_click" or "click" or "type_text" or "key_press" => AgentOperation.ControllingDesktop,
            "update_task_plan" or "remember_project_fact" or "plan" => AgentOperation.Planning,
            "ask_user" or "question" => AgentOperation.AskingUser,
            _ => AgentOperation.Tool,
        };
    }

    /// <summary>
    /// Maps a live agent event to the operation the loader should display, or null when the event does not change what
    /// the assistant is doing (terminal events, plan updates, and similar bookkeeping).
    /// </summary>
    public static AgentOperation? ForEvent(AgentEvent agentEvent)
    {
        ArgumentNullException.ThrowIfNull(agentEvent);

        return agentEvent.Kind switch
        {
            AgentEventKind.TaskStarted => AgentOperation.Planning,
            AgentEventKind.IterationStarted => AgentOperation.Thinking,
            AgentEventKind.ModelRequestStarted => AgentOperation.Thinking,
            AgentEventKind.ModelSwitched => AgentOperation.Retrying,
            AgentEventKind.PromptProgress => AgentOperation.Thinking,
            AgentEventKind.ContextCompacted => AgentOperation.Compacting,
            AgentEventKind.HookTriggered => string.IsNullOrWhiteSpace(agentEvent.ToolName) ? AgentOperation.Thinking : ForToolName(agentEvent.ToolName),
            AgentEventKind.SteeringApplied => AgentOperation.Thinking,
            AgentEventKind.ReasoningDelta => AgentOperation.Thinking,
            AgentEventKind.TextDelta => AgentOperation.Responding,
            AgentEventKind.ModelResponseReceived => AgentOperation.Planning,
            AgentEventKind.ToolCallStreaming or AgentEventKind.ToolCallRequested or AgentEventKind.ToolExecutionStarted or AgentEventKind.ToolOutput => ForToolName(agentEvent.ToolName),
            AgentEventKind.ToolCallRejected or AgentEventKind.ToolExecutionCompleted or AgentEventKind.ToolExecutionFailed => AgentOperation.Reviewing,
            AgentEventKind.SubagentProgress => AgentOperation.Delegating,
            AgentEventKind.ContinuationRequested => AgentOperation.Retrying,
            AgentEventKind.ChangesVerified or AgentEventKind.ChangeVerificationFailed => AgentOperation.Reviewing,
            AgentEventKind.StateChanged => agentEvent.State switch
            {
                AgentState.WaitingForModel => AgentOperation.Thinking,
                AgentState.ExecutingTool => AgentOperation.Tool,
                AgentState.Running => AgentOperation.Planning,
                _ => null,
            },
            _ => null,
        };
    }

    /// <summary>Short status label shown beside the ring while the operation is running.</summary>
    public static string Label(AgentOperation operation) => operation switch
    {
        AgentOperation.Thinking => "Thinking",
        AgentOperation.Planning => "Planning next step",
        AgentOperation.Responding => "Writing response",
        AgentOperation.Reading => "Reading file",
        AgentOperation.Listing => "Listing files",
        AgentOperation.Searching => "Searching code",
        AgentOperation.Editing => "Editing file",
        AgentOperation.Creating => "Creating file",
        AgentOperation.Deleting => "Deleting file",
        AgentOperation.RunningCommand => "Running command",
        AgentOperation.RunningTests => "Running tests",
        AgentOperation.Building => "Building project",
        AgentOperation.Delegating => "Delegating to subagents",
        AgentOperation.SearchingWeb => "Searching the web",
        AgentOperation.ReadingWeb => "Reading webpage",
        AgentOperation.ViewingScreen => "Looking at the screen",
        AgentOperation.ControllingDesktop => "Controlling the desktop",
        AgentOperation.Reviewing => "Reviewing result",
        AgentOperation.Compacting => "Compacting context",
        AgentOperation.Retrying => "Continuing task",
        AgentOperation.Waiting => "Waiting",
        AgentOperation.AskingUser => "Asking you a question",
        _ => "Running tool",
    };
}
