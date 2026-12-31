namespace MOSMOS.Core.Agents;

/// <summary>
/// Exact per-tool icon identity. Every registry tool has its own glyph so trace rows and the in-chat loader can show
/// which concrete tool is running, while aliases share their canonical tool's glyph and unknown or custom tools use
/// <see cref="Generic"/>.
/// </summary>
public enum ToolGlyph
{
    Generic,
    ListFiles,
    ReadFile,
    ReadSymbol,
    ProjectStructure,
    FileInfo,
    SearchCode,
    FindDefinition,
    FindReferences,
    CodeDiagnostics,
    RepoMap,
    SearchWeb,
    ReadWebpage,
    CreateFile,
    WriteFile,
    EditFile,
    ReplaceText,
    ApplyPatch,
    DeleteFile,
    RunCommand,
    RunTests,
    BuildProject,
    DelegateSubagents,
    UpdateTaskPlan,
    RememberFact,
    CaptureScreen,
    ListWindows,
    GetUiTree,
    ActivateWindow,
    MouseClick,
    TypeText,
    KeyPress,
    AskUser,
}

/// <summary>
/// Pure mapping from a tool's registry name to its <see cref="ToolGlyph"/> and short action caption. Kept in Core so
/// icon coverage can be unit tested without WPF; the desktop supplies the matching geometry, colors, and animation.
/// </summary>
public static class ToolGlyphResolver
{
    public static ToolGlyph ForToolName(string? toolName)
    {
        var normalized = (toolName ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "list_files" => ToolGlyph.ListFiles,
            "read_file" => ToolGlyph.ReadFile,
            "read_symbol" => ToolGlyph.ReadSymbol,
            "get_project_structure" => ToolGlyph.ProjectStructure,
            "get_file_info" => ToolGlyph.FileInfo,
            "search_files" or "search" or "grep" => ToolGlyph.SearchCode,
            "find_definition" => ToolGlyph.FindDefinition,
            "find_references" => ToolGlyph.FindReferences,
            "code_diagnostics" => ToolGlyph.CodeDiagnostics,
            "get_repo_map" => ToolGlyph.RepoMap,
            "search_web" or "web_search" => ToolGlyph.SearchWeb,
            "read_webpage" or "fetch_url" => ToolGlyph.ReadWebpage,
            "create_file" => ToolGlyph.CreateFile,
            "write_file" => ToolGlyph.WriteFile,
            "edit_file" => ToolGlyph.EditFile,
            "replace_text" => ToolGlyph.ReplaceText,
            "apply_patch" => ToolGlyph.ApplyPatch,
            "delete_file" => ToolGlyph.DeleteFile,
            "run_command" or "shell" => ToolGlyph.RunCommand,
            "run_tests" or "test" => ToolGlyph.RunTests,
            "build_project" or "build" => ToolGlyph.BuildProject,
            "delegate_subagents" or "subagent" => ToolGlyph.DelegateSubagents,
            "update_task_plan" or "plan" => ToolGlyph.UpdateTaskPlan,
            "remember_project_fact" => ToolGlyph.RememberFact,
            "capture_screen" or "screenshot" => ToolGlyph.CaptureScreen,
            "list_windows" => ToolGlyph.ListWindows,
            "get_ui_tree" => ToolGlyph.GetUiTree,
            "activate_window" => ToolGlyph.ActivateWindow,
            "mouse_click" or "click" => ToolGlyph.MouseClick,
            "type_text" => ToolGlyph.TypeText,
            "key_press" => ToolGlyph.KeyPress,
            "ask_user" or "ask" or "question" => ToolGlyph.AskUser,
            _ => ToolGlyph.Generic,
        };
    }

    /// <summary>Short caption shown before the tool's target in its trace row.</summary>
    public static string Label(ToolGlyph glyph) => glyph switch
    {
        ToolGlyph.ListFiles => "List",
        ToolGlyph.ReadFile => "Read",
        ToolGlyph.ReadSymbol => "Symbol",
        ToolGlyph.ProjectStructure => "Structure",
        ToolGlyph.FileInfo => "Info",
        ToolGlyph.SearchCode => "Search",
        ToolGlyph.FindDefinition => "Definition",
        ToolGlyph.FindReferences => "References",
        ToolGlyph.CodeDiagnostics => "Diagnostics",
        ToolGlyph.RepoMap => "Repo map",
        ToolGlyph.SearchWeb => "Web search",
        ToolGlyph.ReadWebpage => "Web page",
        ToolGlyph.CreateFile => "Create",
        ToolGlyph.WriteFile => "Write",
        ToolGlyph.EditFile => "Edit",
        ToolGlyph.ReplaceText => "Replace",
        ToolGlyph.ApplyPatch => "Patch",
        ToolGlyph.DeleteFile => "Delete",
        ToolGlyph.RunCommand => "Shell",
        ToolGlyph.RunTests => "Tests",
        ToolGlyph.BuildProject => "Build",
        ToolGlyph.DelegateSubagents => "Subagents",
        ToolGlyph.UpdateTaskPlan => "Plan",
        ToolGlyph.RememberFact => "Memory",
        ToolGlyph.CaptureScreen => "Capture",
        ToolGlyph.ListWindows => "Windows",
        ToolGlyph.GetUiTree => "UI tree",
        ToolGlyph.ActivateWindow => "Activate",
        ToolGlyph.MouseClick => "Click",
        ToolGlyph.TypeText => "Type",
        ToolGlyph.KeyPress => "Keys",
        ToolGlyph.AskUser => "Ask user",
        _ => "Tool",
    };
}
