using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

/// <summary>Tool-name policy shared by the agent loop and planner for restricted runs such as plan mode.</summary>
public static class AgentToolPolicy
{
    /// <summary>True when the tool only inspects the workspace, the web, or the task checklist. It can never edit, delete, build, test, or run commands.</summary>
    public static bool IsPlanSafe(string? toolName) => ToolPermissionCatalog.IsPlanSafe(toolName);

    private static readonly HashSet<string> GeneralChatAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "read_file", "list_files", "search_files", "get_file_info", "get_project_structure",
        "create_file", "write_file", "edit_file", "replace_text", "apply_patch", "delete_file",
        "search_web", "read_webpage",
        "capture_screen", "list_windows", "get_ui_tree",
        "activate_window", "mouse_click", "type_text", "key_press",
        "run_command", "update_task_plan", "ask_user",
        "job_start", "job_output", "job_stop",
    };

    public static IReadOnlyList<ToolDefinition> FilterForPlanMode(IReadOnlyList<ToolDefinition> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.Where(tool => IsPlanSafe(tool.Name)).ToArray();
    }

    /// <summary>Tools offered when no project workspace is connected: full-access file tools, web, desktop observation/input, approved commands, and the task checklist.</summary>
    public static bool IsGeneralChatTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && GeneralChatAllowed.Contains(toolName.Trim());

    public static IReadOnlyList<ToolDefinition> FilterForGeneralChat(IReadOnlyList<ToolDefinition> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.Where(tool => IsGeneralChatTool(tool.Name)).ToArray();
    }
}
