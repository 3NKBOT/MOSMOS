using System.Windows.Media;
using MOSMOS.Core.Agents;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>Colored outline glyph plus tinted badge brushes shared by tool trace rows and the in-chat loader.</summary>
public sealed record ToolIconVisual(Geometry Glyph, Brush Stroke, Brush Badge, Brush BadgeBorder);

/// <summary>
/// Black-workbench icon catalog: every registry tool gets its own outline glyph, accent color, and tinted badge, while
/// non-tool loader phases use operation-level glyphs. Geometries and brushes are frozen and shared across rows.
/// </summary>
public static class ToolIconVisuals
{
    private static readonly Geometry InfoGeometry = Parse("M8,1.5 A6.5,6.5 0 1 1 8,14.5 A6.5,6.5 0 1 1 8,1.5 Z M8,7 V11 M8,4.8 V5.2");
    private static readonly Geometry ReadSymbolGeometry = Parse("M6,2.5 C4.6,2.5 4.8,4.2 4.8,5.4 C4.8,6.8 3.8,8 2.5,8 C3.8,8 4.8,9.2 4.8,10.6 C4.8,11.8 4.6,13.5 6,13.5 M10,2.5 C11.4,2.5 11.2,4.2 11.2,5.4 C11.2,6.8 12.2,8 13.5,8 C12.2,8 11.2,9.2 11.2,10.6 C11.2,11.8 11.4,13.5 10,13.5 M7.2,8 H8.8");
    private static readonly Geometry ProjectStructureGeometry = Parse("M3,2 V13.5 M3,5 H8.5 M3,11 H8.5 M8.5,5 V11 M8.5,8 H13.5");
    private static readonly Geometry FindDefinitionGeometry = Parse("M8,3.5 A4.5,4.5 0 1 1 8,12.5 A4.5,4.5 0 1 1 8,3.5 Z M8,1.5 V3.5 M8,12.5 V14.5 M1.5,8 H3.5 M12.5,8 H14.5 M8,8 H8.1");
    private static readonly Geometry FindReferencesGeometry = Parse("M5.5,2.5 H13 V11.5 M3,4.5 H10.5 V14.5 H3 Z M5,7.5 H8.5 M5,10 H8.5");
    private static readonly Geometry CodeDiagnosticsGeometry = Parse("M8,2 L14.5,13.5 H1.5 Z M8,6 V9.5 M8,11.5 V11.6");
    private static readonly Geometry RepoMapGeometry = Parse("M2,4.5 L6,2.5 L10,5 L14,3 V12 L10,14 L6,11.5 L2,13.5 Z M6,2.5 V11.5 M10,5 V14");
    private static readonly Geometry WriteFileGeometry = Parse("M4,1.5 H9.5 L12.5,4.5 V8.5 M9.5,1.5 V4.5 H12.5 M4,1.5 V14.5 H8 M6,7.5 H10 M6,10 H8.5 M9.5,13 L13,9.5 L14.5,11 L11,14.5 L9,15 Z");
    private static readonly Geometry ReplaceTextGeometry = Parse("M2.5,5.5 H12.5 M9.5,2.5 L12.5,5.5 L9.5,8.5 M13.5,10.5 H3.5 M6.5,7.5 L3.5,10.5 L6.5,13.5");
    private static readonly Geometry ApplyPatchGeometry = Parse("M2.5,10 L10,2.5 L13.5,6 L6,13.5 Z M7.2,7.2 L8.8,8.8 M8,7.2 L7.2,8.8");
    private static readonly Geometry CaptureScreenGeometry = Parse("M1.5,3 H14.5 V11.5 H1.5 Z M5,14.2 H11 M8,11.5 V14.2 M4,5.5 H6 M4,7.5 H8");
    private static readonly Geometry ListWindowsGeometry = Parse("M1.5,5 H10.5 V14 H1.5 Z M4.5,5 V2 H14.5 V11 H10.5");
    private static readonly Geometry GetUiTreeGeometry = Parse("M2,2 H6.5 V5 H2 Z M10,6.5 H14.5 V9.5 H10 Z M10,11.5 H14.5 V14.5 H10 Z M4.25,5 V8 H10 M4.25,8 V13 H10");
    private static readonly Geometry ActivateWindowGeometry = Parse("M2,3 H14 V13 H2 Z M2,6 H14 M8,11.5 V7.5 M6,9.5 L8,7.5 L10,9.5");
    private static readonly Geometry MouseClickGeometry = Parse("M4,2 L4,12.5 L7,9.8 L9.2,14 L11,13 L8.8,9.2 L12.5,8.8 Z");
    private static readonly Geometry TypeTextGeometry = Parse("M1.5,4.5 H14.5 V11.5 H1.5 Z M4,7 H4.2 M6.5,7 H6.7 M9,7 H9.2 M11.5,7 H11.7 M4.8,9.5 H11.2");
    private static readonly Geometry KeyPressGeometry = Parse("M5.5,5.5 A3,3 0 1 1 5.5,11.5 A3,3 0 1 1 5.5,5.5 Z M8.5,8.5 H14.5 M11.5,8.5 V10.5 M13.5,8.5 V10.5");
    private static readonly Geometry RememberFactGeometry = Parse("M4.5,2 H11.5 V14 L8,11.5 L4.5,14 Z M6.5,6 L7.5,7 L9.5,5");
    private static readonly Geometry GenericToolGeometry = Parse("M6,1.5 V4.5 M10,1.5 V4.5 M4.5,4.5 H11.5 V7.5 A3.5,3.5 0 0 1 4.5,7.5 Z M8,11 V14.5");

    private static readonly List<(ToolIconVisual Visual, byte Red, byte Green, byte Blue)> CreatedVisuals = [];

    private static readonly ToolIconVisual Generic = Create(GenericToolGeometry, 0xB9C4BE);
    private static readonly ToolIconVisual ListFiles = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Listing), 0x7FBF9E);
    private static readonly ToolIconVisual ReadFile = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Reading), 0x5FD3C4);
    private static readonly ToolIconVisual ReadSymbol = Create(ReadSymbolGeometry, 0x4CB8E8);
    private static readonly ToolIconVisual ProjectStructure = Create(ProjectStructureGeometry, 0xA9C97F);
    private static readonly ToolIconVisual FileInfo = Create(InfoGeometry, 0x9BB7B0);
    private static readonly ToolIconVisual SearchCode = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Searching), 0xEBC47F);
    private static readonly ToolIconVisual FindDefinition = Create(FindDefinitionGeometry, 0x6FA8FF);
    private static readonly ToolIconVisual FindReferences = Create(FindReferencesGeometry, 0xA78BFA);
    private static readonly ToolIconVisual CodeDiagnostics = Create(CodeDiagnosticsGeometry, 0xF78C6C);
    private static readonly ToolIconVisual RepoMap = Create(RepoMapGeometry, 0x63C7D6);
    private static readonly ToolIconVisual SearchWeb = Create(AgentOperationVisuals.GlyphFor(AgentOperation.SearchingWeb), 0x3FC1F0);
    private static readonly ToolIconVisual ReadWebpage = Create(AgentOperationVisuals.GlyphFor(AgentOperation.ReadingWeb), 0x7AA7FF);
    private static readonly ToolIconVisual CreateFile = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Creating), 0x63D6A0);
    private static readonly ToolIconVisual WriteFile = Create(WriteFileGeometry, 0xA6D96A);
    private static readonly ToolIconVisual EditFile = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Editing), 0xE2A44C);
    private static readonly ToolIconVisual ReplaceText = Create(ReplaceTextGeometry, 0xF5B36B);
    private static readonly ToolIconVisual ApplyPatch = Create(ApplyPatchGeometry, 0xF08FA8);
    private static readonly ToolIconVisual DeleteFile = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Deleting), 0xF07167);
    private static readonly ToolIconVisual RunCommand = Create(AgentOperationVisuals.GlyphFor(AgentOperation.RunningCommand), 0x7DB79B);
    private static readonly ToolIconVisual RunTests = Create(AgentOperationVisuals.GlyphFor(AgentOperation.RunningTests), 0x6EE7B7);
    private static readonly ToolIconVisual BuildProject = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Building), 0xB18CFF);
    private static readonly ToolIconVisual DelegateSubagents = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Delegating), 0xE58FD8);
    private static readonly ToolIconVisual UpdateTaskPlan = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Planning), 0xCDD67A);
    private static readonly ToolIconVisual RememberFact = Create(RememberFactGeometry, 0xC9A6F0);
    private static readonly ToolIconVisual CaptureScreen = Create(CaptureScreenGeometry, 0x5AD1E8);
    private static readonly ToolIconVisual ListWindows = Create(ListWindowsGeometry, 0x8FA8F5);
    private static readonly ToolIconVisual GetUiTree = Create(GetUiTreeGeometry, 0xB48CF0);
    private static readonly ToolIconVisual ActivateWindow = Create(ActivateWindowGeometry, 0xF2B45A);
    private static readonly ToolIconVisual MouseClick = Create(MouseClickGeometry, 0xF58FA0);
    private static readonly ToolIconVisual TypeText = Create(TypeTextGeometry, 0x9CD67A);
    private static readonly ToolIconVisual KeyPress = Create(KeyPressGeometry, 0xE8D27A);
    private static readonly ToolIconVisual AskUser = Create(AgentOperationVisuals.GlyphFor(AgentOperation.AskingUser), 0xF2B35C);

    private static readonly IReadOnlyDictionary<ToolGlyph, ToolIconVisual> ToolStyles = new Dictionary<ToolGlyph, ToolIconVisual>
    {
        [ToolGlyph.Generic] = Generic,
        [ToolGlyph.ListFiles] = ListFiles,
        [ToolGlyph.ReadFile] = ReadFile,
        [ToolGlyph.ReadSymbol] = ReadSymbol,
        [ToolGlyph.ProjectStructure] = ProjectStructure,
        [ToolGlyph.FileInfo] = FileInfo,
        [ToolGlyph.SearchCode] = SearchCode,
        [ToolGlyph.FindDefinition] = FindDefinition,
        [ToolGlyph.FindReferences] = FindReferences,
        [ToolGlyph.CodeDiagnostics] = CodeDiagnostics,
        [ToolGlyph.RepoMap] = RepoMap,
        [ToolGlyph.SearchWeb] = SearchWeb,
        [ToolGlyph.ReadWebpage] = ReadWebpage,
        [ToolGlyph.CreateFile] = CreateFile,
        [ToolGlyph.WriteFile] = WriteFile,
        [ToolGlyph.EditFile] = EditFile,
        [ToolGlyph.ReplaceText] = ReplaceText,
        [ToolGlyph.ApplyPatch] = ApplyPatch,
        [ToolGlyph.DeleteFile] = DeleteFile,
        [ToolGlyph.RunCommand] = RunCommand,
        [ToolGlyph.RunTests] = RunTests,
        [ToolGlyph.BuildProject] = BuildProject,
        [ToolGlyph.DelegateSubagents] = DelegateSubagents,
        [ToolGlyph.UpdateTaskPlan] = UpdateTaskPlan,
        [ToolGlyph.RememberFact] = RememberFact,
        [ToolGlyph.CaptureScreen] = CaptureScreen,
        [ToolGlyph.ListWindows] = ListWindows,
        [ToolGlyph.GetUiTree] = GetUiTree,
        [ToolGlyph.ActivateWindow] = ActivateWindow,
        [ToolGlyph.MouseClick] = MouseClick,
        [ToolGlyph.TypeText] = TypeText,
        [ToolGlyph.KeyPress] = KeyPress,
        [ToolGlyph.AskUser] = AskUser,
    };

    private static readonly IReadOnlyDictionary<AgentOperation, ToolIconVisual> OperationStyles = new Dictionary<AgentOperation, ToolIconVisual>
    {
        [AgentOperation.Thinking] = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Thinking), 0xE2A44C),
        [AgentOperation.Planning] = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Planning), 0xCDD67A),
        [AgentOperation.Responding] = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Responding), 0xE8DCC8),
        [AgentOperation.Reading] = ReadFile,
        [AgentOperation.Listing] = ListFiles,
        [AgentOperation.Searching] = SearchCode,
        [AgentOperation.Editing] = EditFile,
        [AgentOperation.Creating] = CreateFile,
        [AgentOperation.Deleting] = DeleteFile,
        [AgentOperation.RunningCommand] = RunCommand,
        [AgentOperation.RunningTests] = RunTests,
        [AgentOperation.Building] = BuildProject,
        [AgentOperation.Delegating] = DelegateSubagents,
        [AgentOperation.SearchingWeb] = SearchWeb,
        [AgentOperation.ReadingWeb] = ReadWebpage,
        [AgentOperation.ViewingScreen] = CaptureScreen,
        [AgentOperation.ControllingDesktop] = MouseClick,
        [AgentOperation.Reviewing] = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Reviewing), 0xF0C05A),
        [AgentOperation.Compacting] = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Compacting), 0x9BB7B0),
        [AgentOperation.Retrying] = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Retrying), 0xF29A7A),
        [AgentOperation.Waiting] = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Waiting), 0x9BB7B0),
        [AgentOperation.AskingUser] = AskUser,
        [AgentOperation.Tool] = Create(AgentOperationVisuals.GlyphFor(AgentOperation.Tool), 0xB9C4BE),
    };

    public static ToolIconVisual ForGlyph(ToolGlyph glyph) =>
        ToolStyles.TryGetValue(glyph, out var visual) ? visual : Generic;

    public static ToolIconVisual ForToolName(string? toolName) =>
        ForGlyph(ToolGlyphResolver.ForToolName(toolName));

    public static ToolIconVisual ForOperation(AgentOperation operation) =>
        OperationStyles.TryGetValue(operation, out var visual) ? visual : OperationStyles[AgentOperation.Tool];

    /// <summary>
    /// Picks the exact tool icon when the event carries a known tool name, and otherwise falls back to the
    /// operation-level glyph so non-tool phases (thinking, planning, responding, reviewing) keep their own icon.
    /// </summary>
    public static ToolIconVisual Resolve(AgentOperation operation, string? toolName) =>
        string.IsNullOrWhiteSpace(toolName)
            ? ForOperation(operation)
            : ForToolName(toolName);

    /// <summary>
    /// Recolours icon strokes and badges for the active theme: pastel originals for dark colour themes, darkened
    /// versions for light themes, and neutral luminance-matched greys for the monochrome theme.
    /// </summary>
    public static void SetTheme(bool light, bool monochrome = false)
    {
        foreach (var (visual, red, green, blue) in CreatedVisuals)
        {
            var stroke = (SolidColorBrush)visual.Stroke;
            var badge = (SolidColorBrush)visual.Badge;
            var badgeBorder = (SolidColorBrush)visual.BadgeBorder;
            byte r;
            byte g;
            byte b;

            if (monochrome)
            {
                var luminance = (0.2126 * red) + (0.7152 * green) + (0.0722 * blue);
                var grey = (byte)Math.Round(176 + (luminance * 79.0 / 255.0));
                if (light)
                {
                    grey = (byte)Math.Round(grey * 0.56);
                }

                r = grey;
                g = grey;
                b = grey;
            }
            else
            {
                var factor = light ? 0.56 : 1.0;
                r = (byte)Math.Round(red * factor);
                g = (byte)Math.Round(green * factor);
                b = (byte)Math.Round(blue * factor);
            }

            stroke.Color = Color.FromRgb(r, g, b);
            badge.Color = Color.FromArgb(light ? (byte)0x1F : (byte)0x24, r, g, b);
            badgeBorder.Color = Color.FromArgb(light ? (byte)0x59 : (byte)0x66, r, g, b);
        }
    }

    private static ToolIconVisual Create(Geometry glyph, uint rgb)
    {
        var red = (byte)(rgb >> 16);
        var green = (byte)(rgb >> 8);
        var blue = (byte)rgb;
        var stroke = new SolidColorBrush(Color.FromRgb(red, green, blue));
        var badge = new SolidColorBrush(Color.FromArgb(0x24, red, green, blue));
        var badgeBorder = new SolidColorBrush(Color.FromArgb(0x66, red, green, blue));
        var visual = new ToolIconVisual(glyph, stroke, badge, badgeBorder);
        CreatedVisuals.Add((visual, red, green, blue));
        return visual;
    }

    private static Geometry Parse(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }
}
