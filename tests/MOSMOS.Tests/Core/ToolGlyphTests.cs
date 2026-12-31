using MOSMOS.Core.Agents;

namespace MOSMOS.Tests.Core;

public sealed class ToolGlyphTests
{
    public static TheoryData<string, ToolGlyph> RegistryTools => new()
    {
        { "list_files", ToolGlyph.ListFiles },
        { "read_file", ToolGlyph.ReadFile },
        { "read_symbol", ToolGlyph.ReadSymbol },
        { "get_project_structure", ToolGlyph.ProjectStructure },
        { "get_file_info", ToolGlyph.FileInfo },
        { "search_files", ToolGlyph.SearchCode },
        { "find_definition", ToolGlyph.FindDefinition },
        { "find_references", ToolGlyph.FindReferences },
        { "code_diagnostics", ToolGlyph.CodeDiagnostics },
        { "get_repo_map", ToolGlyph.RepoMap },
        { "search_web", ToolGlyph.SearchWeb },
        { "read_webpage", ToolGlyph.ReadWebpage },
        { "create_file", ToolGlyph.CreateFile },
        { "write_file", ToolGlyph.WriteFile },
        { "edit_file", ToolGlyph.EditFile },
        { "replace_text", ToolGlyph.ReplaceText },
        { "apply_patch", ToolGlyph.ApplyPatch },
        { "delete_file", ToolGlyph.DeleteFile },
        { "run_command", ToolGlyph.RunCommand },
        { "run_tests", ToolGlyph.RunTests },
        { "build_project", ToolGlyph.BuildProject },
        { "delegate_subagents", ToolGlyph.DelegateSubagents },
        { "update_task_plan", ToolGlyph.UpdateTaskPlan },
        { "remember_project_fact", ToolGlyph.RememberFact },
        { "capture_screen", ToolGlyph.CaptureScreen },
        { "list_windows", ToolGlyph.ListWindows },
        { "get_ui_tree", ToolGlyph.GetUiTree },
        { "activate_window", ToolGlyph.ActivateWindow },
        { "mouse_click", ToolGlyph.MouseClick },
        { "type_text", ToolGlyph.TypeText },
        { "key_press", ToolGlyph.KeyPress },
        { "ask_user", ToolGlyph.AskUser },
    };

    [Theory]
    [MemberData(nameof(RegistryTools))]
    public void ForToolName_MapsEveryRegistryToolToItsOwnGlyph(string toolName, ToolGlyph expected)
    {
        Assert.Equal(expected, ToolGlyphResolver.ForToolName(toolName));
    }

    [Fact]
    public void ForToolName_EveryRegistryToolHasADistinctGlyph()
    {
        var glyphs = RegistryTools.Select(row => (ToolGlyph)row[1]).ToArray();

        Assert.Equal(glyphs.Length, glyphs.Distinct().Count());
        Assert.DoesNotContain(ToolGlyph.Generic, glyphs);
    }

    [Theory]
    [InlineData("search", ToolGlyph.SearchCode)]
    [InlineData("grep", ToolGlyph.SearchCode)]
    [InlineData("shell", ToolGlyph.RunCommand)]
    [InlineData("test", ToolGlyph.RunTests)]
    [InlineData("build", ToolGlyph.BuildProject)]
    [InlineData("subagent", ToolGlyph.DelegateSubagents)]
    [InlineData("web_search", ToolGlyph.SearchWeb)]
    [InlineData("fetch_url", ToolGlyph.ReadWebpage)]
    [InlineData("plan", ToolGlyph.UpdateTaskPlan)]
    [InlineData("screenshot", ToolGlyph.CaptureScreen)]
    [InlineData("click", ToolGlyph.MouseClick)]
    [InlineData("  READ_FILE  ", ToolGlyph.ReadFile)]
    public void ForToolName_MapsAliasesToTheirCanonicalGlyph(string toolName, ToolGlyph expected)
    {
        Assert.Equal(expected, ToolGlyphResolver.ForToolName(toolName));
    }

    [Theory]
    [InlineData("mcp__server__custom_tool")]
    [InlineData("unknown_tool")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ForToolName_UnknownOrCustomTool_FallsBackToGeneric(string? toolName)
    {
        Assert.Equal(ToolGlyph.Generic, ToolGlyphResolver.ForToolName(toolName));
    }

    [Fact]
    public void Label_ReturnsDistinctNonEmptyCaptionForEveryGlyph()
    {
        var labels = Enum.GetValues<ToolGlyph>().Select(ToolGlyphResolver.Label).ToArray();

        Assert.All(labels, label => Assert.False(string.IsNullOrWhiteSpace(label)));
        Assert.Equal(labels.Length, labels.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
