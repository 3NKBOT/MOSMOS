using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using MOSMOS.Core.Text;

namespace MOSMOS.Desktop;

/// <summary>Theme-driven syntax and editor colours applied by the theme service.</summary>
internal sealed class CodePalette
{
    public Color Plain { get; init; } = Color.FromRgb(0xE8, 0xE8, 0xEE);
    public Color Keyword { get; init; } = Color.FromRgb(0xF0, 0xBE, 0x6A);
    public Color String { get; init; } = Color.FromRgb(0x8F, 0xD6, 0xAE);
    public Color Comment { get; init; } = Color.FromRgb(0x8A, 0x94, 0x90);
    public Color Number { get; init; } = Color.FromRgb(0xF0, 0x9A, 0x7E);
    public Color Type { get; init; } = Color.FromRgb(0xF5, 0xF5, 0xF7);
    public Color Function { get; init; } = Color.FromRgb(0xE4, 0xC9, 0x89);
    public Color Member { get; init; } = Color.FromRgb(0xA8, 0xC7, 0xD9);
    public Color DiffAdded { get; init; } = Color.FromRgb(0x63, 0xD6, 0xA0);
    public Color DiffRemoved { get; init; } = Color.FromRgb(0xF0, 0x4E, 0x52);
    public Color DiffHeader { get; init; } = Color.FromRgb(0xE2, 0xA4, 0x4C);
    public Color Gutter { get; init; } = Color.FromRgb(0x6F, 0x73, 0x7C);
    public Color Header { get; init; } = Color.FromRgb(0xF1, 0xC7, 0x7C);
    public Color Background { get; init; } = Color.FromRgb(0x0C, 0x0C, 0x0F);
    public Color Border { get; init; } = Color.FromRgb(0x2A, 0x2A, 0x31);
    public Color HeaderBackground { get; init; } = Color.FromRgb(0x14, 0x14, 0x1A);
    public Color HighlightLine { get; init; } = Color.FromArgb(0x26, 0xE2, 0xA4, 0x4C);
    public Color PathForeground { get; init; } = Color.FromRgb(0xF1, 0xC7, 0x7C);
    public Color PathBackground { get; init; } = Color.FromRgb(0x2B, 0x23, 0x14);
    public Color InlineCodeForeground { get; init; } = Color.FromRgb(0xE8, 0xE8, 0xEE);
    public Color InlineCodeBackground { get; init; } = Color.FromRgb(0x1E, 0x1E, 0x25);
    public Color EditorBackground { get; init; } = Color.FromRgb(0x05, 0x05, 0x06);
    public Color EditorToolbarBackground { get; init; } = Color.FromRgb(0x0A, 0x0A, 0x0C);
    public Color EditorGutterBackground { get; init; } = Color.FromRgb(0x08, 0x08, 0x0A);
    public Color EditorForeground { get; init; } = Color.FromRgb(0xE8, 0xE8, 0xEE);
    public Color Selection { get; init; } = Color.FromRgb(0x2B, 0x2B, 0x33);
    public Color Accent { get; init; } = Color.FromRgb(0xE2, 0xA4, 0x4C);
}

/// <summary>
/// Shared syntax palette for chat code blocks, tool previews, the side code preview panel and the source editor.
/// Brushes are not frozen so a theme switch recolours already-rendered code in place.
/// </summary>
internal static class CodeTheme
{
    public static readonly FontFamily MonoFontFamily = new("Cascadia Mono, Consolas");

    public static readonly SolidColorBrush Plain = Create();
    public static readonly SolidColorBrush Keyword = Create();
    public static readonly SolidColorBrush String = Create();
    public static readonly SolidColorBrush Comment = Create();
    public static readonly SolidColorBrush Number = Create();
    public static readonly SolidColorBrush Type = Create();
    public static readonly SolidColorBrush Function = Create();
    public static readonly SolidColorBrush Member = Create();
    public static readonly SolidColorBrush DiffAdded = Create();
    public static readonly SolidColorBrush DiffRemoved = Create();
    public static readonly SolidColorBrush DiffHeader = Create();
    public static readonly SolidColorBrush Gutter = Create();
    public static readonly SolidColorBrush Header = Create();
    public static readonly SolidColorBrush Background = Create();
    public static readonly SolidColorBrush Border = Create();
    public static readonly SolidColorBrush HeaderBackground = Create();
    public static readonly SolidColorBrush HighlightLine = Create();
    public static readonly SolidColorBrush PathForeground = Create();
    public static readonly SolidColorBrush PathBackground = Create();
    public static readonly SolidColorBrush InlineCodeForeground = Create();
    public static readonly SolidColorBrush InlineCodeBackground = Create();
    public static readonly SolidColorBrush EditorBackground = Create();
    public static readonly SolidColorBrush EditorToolbarBackground = Create();
    public static readonly SolidColorBrush EditorGutterBackground = Create();
    public static readonly SolidColorBrush EditorForeground = Create();
    public static readonly SolidColorBrush Selection = Create();
    public static readonly SolidColorBrush Accent = Create();

    public static void Apply(CodePalette palette)
    {
        Plain.Color = palette.Plain;
        Keyword.Color = palette.Keyword;
        String.Color = palette.String;
        Comment.Color = palette.Comment;
        Number.Color = palette.Number;
        Type.Color = palette.Type;
        Function.Color = palette.Function;
        Member.Color = palette.Member;
        DiffAdded.Color = palette.DiffAdded;
        DiffRemoved.Color = palette.DiffRemoved;
        DiffHeader.Color = palette.DiffHeader;
        Gutter.Color = palette.Gutter;
        Header.Color = palette.Header;
        Background.Color = palette.Background;
        Border.Color = palette.Border;
        HeaderBackground.Color = palette.HeaderBackground;
        HighlightLine.Color = palette.HighlightLine;
        PathForeground.Color = palette.PathForeground;
        PathBackground.Color = palette.PathBackground;
        InlineCodeForeground.Color = palette.InlineCodeForeground;
        InlineCodeBackground.Color = palette.InlineCodeBackground;
        EditorBackground.Color = palette.EditorBackground;
        EditorToolbarBackground.Color = palette.EditorToolbarBackground;
        EditorGutterBackground.Color = palette.EditorGutterBackground;
        EditorForeground.Color = palette.EditorForeground;
        Selection.Color = palette.Selection;
        Accent.Color = palette.Accent;
    }

    public static Brush BrushFor(CodeTokenKind kind) => kind switch
    {
        CodeTokenKind.Keyword or CodeTokenKind.Tag => Keyword,
        CodeTokenKind.String => String,
        CodeTokenKind.Comment => Comment,
        CodeTokenKind.Number => Number,
        CodeTokenKind.Type => Type,
        CodeTokenKind.Function => Function,
        CodeTokenKind.Attribute or CodeTokenKind.Property => Member,
        CodeTokenKind.DiffAdded => DiffAdded,
        CodeTokenKind.DiffRemoved => DiffRemoved,
        CodeTokenKind.DiffHeader => DiffHeader,
        CodeTokenKind.Gutter => Gutter,
        CodeTokenKind.Header => Header,
        _ => Plain,
    };

    public static void StyleRun(Run run, CodeTokenKind kind)
    {
        run.Foreground = BrushFor(kind);
        if (kind == CodeTokenKind.Comment)
        {
            run.FontStyle = FontStyles.Italic;
        }
        else if (kind is CodeTokenKind.Header or CodeTokenKind.Keyword or CodeTokenKind.Tag
            or CodeTokenKind.Type or CodeTokenKind.DiffAdded or CodeTokenKind.DiffHeader or CodeTokenKind.Function)
        {
            run.FontWeight = FontWeights.SemiBold;
        }
        else if (kind == CodeTokenKind.DiffRemoved)
        {
            run.FontStyle = FontStyles.Italic;
        }
    }

    private static SolidColorBrush Create() => new(Colors.Transparent);
}
