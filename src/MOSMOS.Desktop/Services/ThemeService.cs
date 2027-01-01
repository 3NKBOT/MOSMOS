using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MOSMOS.Desktop.ViewModels;
using MOSMOS.Models;

namespace MOSMOS.Desktop.Services;

/// <summary>Picker entry shown in Settings &gt; Appearance. Preview brushes are frozen snapshots of the palette.</summary>
public sealed class ThemeOption
{
    internal ThemeOption(ThemeDefinition definition)
    {
        Id = definition.Id;
        Name = definition.Name;
        Description = definition.Description;
        ModeLabel = definition.IsLight ? "LIGHT" : "DARK";

        PreviewGround = Frozen(ThemeService.Hex(definition.Ground));
        PreviewSidebar = Frozen(ThemeService.Hex(definition.Sidebar));
        PreviewSurface = Frozen(ThemeService.Hex(definition.Surface));
        PreviewCard = Frozen(ThemeService.Hex(definition.Card));
        PreviewBorder = Frozen(ThemeService.Hex(definition.Border));
        PreviewText = Frozen(ThemeService.Hex(definition.TextPrimary));
        PreviewMuted = Frozen(ThemeService.Hex(definition.TextMuted));
        PreviewAccent = Frozen(ThemeService.Hex(definition.Accent));
        PreviewOnAccent = Frozen(ThemeService.Hex(definition.OnAccent));
        PreviewAccentSoft = Frozen(ThemeService.Hex(definition.Accent), 0x26);
    }

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    public string ModeLabel { get; }

    public Brush PreviewGround { get; }

    public Brush PreviewSidebar { get; }

    public Brush PreviewSurface { get; }

    public Brush PreviewCard { get; }

    public Brush PreviewBorder { get; }

    public Brush PreviewText { get; }

    public Brush PreviewMuted { get; }

    public Brush PreviewAccent { get; }

    public Brush PreviewOnAccent { get; }

    public Brush PreviewAccentSoft { get; }

    private static Brush Frozen(Color color, byte alpha = 0xFF)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }
}

internal sealed record ThemeDefinition(
    string Id,
    string Name,
    string Description,
    bool IsLight,
    string Ground,
    string Sidebar,
    string Surface,
    string Card,
    string Raised,
    string Input,
    string Border,
    string BorderStrong,
    string Divider,
    string Selection,
    string TextPrimary,
    string TextSecondary,
    string TextMuted,
    string Accent,
    string AccentText,
    string OnAccent,
    string FocusRing,
    string Success,
    string Warning,
    string Danger,
    string GradientMid,
    string ChatCardHover,
    string ComposerSurface,
    string ComposerBorder,
    string ComposerHover,
    string ComposerModel,
    string ControlHover,
    string ControlPressed,
    bool IsMonochrome = false);

public sealed class CodePreviewThemeOption
{
    internal CodePreviewThemeOption(string id, string name, CodePalette palette)
    {
        Id = id;
        Name = name;
        PreviewBackground = FrozenBrush(palette.Background);
        PreviewKeyword = FrozenBrush(palette.Keyword);
        PreviewString = FrozenBrush(palette.String);
        PreviewText = FrozenBrush(palette.Plain);
    }

    public string Id { get; }
    public string Name { get; }
    public Brush PreviewBackground { get; }
    public Brush PreviewKeyword { get; }
    public Brush PreviewString { get; }
    public Brush PreviewText { get; }

    private static Brush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

internal sealed record InterfaceFontDefinition(string Id, string UiFamily, string DisplayFamily);

internal sealed record ConversationWidthDefinition(string Id, double AssistantMaxWidth, double UserBubbleMaxWidth);

/// <summary>
/// Applies colour, typography, reading width and motion preferences to the live application. Every XAML brush,
/// interface font and layout token reference is a DynamicResource lookup, so replacing the resource entries repaints
/// and relayouts the whole window immediately. Syntax colours, tool icon tints, code editor surfaces and the native
/// title bar follow the same theme palette.
/// </summary>
public sealed class ThemeService
{
    private static readonly ThemeDefinition[] Definitions =
    [
        new(
            Id: "forge",
            Name: "Forge",
            Description: "Obsidian workbench with warm brass accents. The original MOSMOS palette.",
            IsLight: false,
            Ground: "#09090B", Sidebar: "#050506", Surface: "#0C0C0E", Card: "#131316", Raised: "#1C1C22",
            Input: "#050506", Border: "#2B2B32", BorderStrong: "#3A3A42", Divider: "#1E1E24", Selection: "#25252C",
            TextPrimary: "#F5F5F7", TextSecondary: "#C8C8D0", TextMuted: "#90909B",
            Accent: "#E2A44C", AccentText: "#EBD3AA", OnAccent: "#09090B", FocusRing: "#F1C77C",
            Success: "#63D6A0", Warning: "#E7B55E", Danger: "#F04E52",
            GradientMid: "#0D0D10", ChatCardHover: "#1C1C21",
            ComposerSurface: "#1B1B1F", ComposerBorder: "#35353D", ComposerHover: "#27272D", ComposerModel: "#9A9AA6",
            ControlHover: "#2A2A33", ControlPressed: "#35353F"),
        new(
            Id: "midnight",
            Name: "Midnight",
            Description: "Deep navy surfaces with electric blue instrumentation.",
            IsLight: false,
            Ground: "#070A11", Sidebar: "#04060B", Surface: "#0A0E17", Card: "#101623", Raised: "#18202F",
            Input: "#04060B", Border: "#212C40", BorderStrong: "#2F3D55", Divider: "#161E2E", Selection: "#1B2537",
            TextPrimary: "#F2F5FB", TextSecondary: "#C3CCDC", TextMuted: "#8894AB",
            Accent: "#5B9DFF", AccentText: "#BBD4FF", OnAccent: "#05101F", FocusRing: "#8DB8FF",
            Success: "#56D6A0", Warning: "#E9B65C", Danger: "#F2585C",
            GradientMid: "#0B1019", ChatCardHover: "#161F2F",
            ComposerSurface: "#121A28", ComposerBorder: "#2A374D", ComposerHover: "#1B2536", ComposerModel: "#93A2BC",
            ControlHover: "#1F2A3D", ControlPressed: "#28364E"),
        new(
            Id: "verdant",
            Name: "Verdant",
            Description: "Forest-black surfaces with a fresh emerald signal colour.",
            IsLight: false,
            Ground: "#070D0B", Sidebar: "#040806", Surface: "#0A120F", Card: "#101B17", Raised: "#17261F",
            Input: "#040806", Border: "#1F3229", BorderStrong: "#2B4438", Divider: "#14211B", Selection: "#1B2B23",
            TextPrimary: "#F1F7F4", TextSecondary: "#C0D2C8", TextMuted: "#84998D",
            Accent: "#45D6A0", AccentText: "#A9F0D2", OnAccent: "#04130D", FocusRing: "#7EE9C0",
            Success: "#45D6A0", Warning: "#E5BC62", Danger: "#EF5F63",
            GradientMid: "#09110E", ChatCardHover: "#15241D",
            ComposerSurface: "#111D18", ComposerBorder: "#274036", ComposerHover: "#192B23", ComposerModel: "#8CA398",
            ControlHover: "#1D3027", ControlPressed: "#254038"),
        new(
            Id: "amethyst",
            Name: "Amethyst",
            Description: "Plum-black surfaces with soft violet highlights.",
            IsLight: false,
            Ground: "#0A0812", Sidebar: "#06040C", Surface: "#0E0B18", Card: "#151022", Raised: "#1E1830",
            Input: "#06040C", Border: "#2A2340", BorderStrong: "#3A3157", Divider: "#1A152A", Selection: "#241D3A",
            TextPrimary: "#F5F2FC", TextSecondary: "#CBC3DE", TextMuted: "#9389AD",
            Accent: "#A78BFA", AccentText: "#D4C6FF", OnAccent: "#0F0722", FocusRing: "#C2AEFF",
            Success: "#5FD6A6", Warning: "#E7B862", Danger: "#F25F76",
            GradientMid: "#0D0A17", ChatCardHover: "#1A1429",
            ComposerSurface: "#171226", ComposerBorder: "#342B52", ComposerHover: "#211A36", ComposerModel: "#9C92B8",
            ControlHover: "#251E3C", ControlPressed: "#2F2749"),
        new(
            Id: "daylight",
            Name: "Daylight",
            Description: "Warm paper surfaces with dark ink and burnt-amber accents.",
            IsLight: true,
            Ground: "#F4F2EC", Sidebar: "#ECE9E1", Surface: "#FBFAF7", Card: "#FFFFFF", Raised: "#F0EEE7",
            Input: "#FFFFFF", Border: "#D9D5CB", BorderStrong: "#BFB9AC", Divider: "#E4E0D7", Selection: "#E8E3D7",
            TextPrimary: "#1C1B18", TextSecondary: "#403D36", TextMuted: "#6E6A60",
            Accent: "#B45309", AccentText: "#8A3F06", OnAccent: "#FFFFFF", FocusRing: "#C2761B",
            Success: "#1E8E5A", Warning: "#A66A12", Danger: "#C4312F",
            GradientMid: "#EFECE5", ChatCardHover: "#F2EFE8",
            ComposerSurface: "#FFFFFF", ComposerBorder: "#D2CDC2", ComposerHover: "#F3F1EB", ComposerModel: "#6E6A60",
            ControlHover: "#E7E3D9", ControlPressed: "#DBD6CA"),
        new(
            Id: "mono",
            Name: "Black & White",
            Description: "Pure black, paper white and neutral greys for the workspace chrome, while chat keeps its color coding.",
            IsLight: false,
            Ground: "#000000", Sidebar: "#000000", Surface: "#0A0A0A", Card: "#121212", Raised: "#1C1C1C",
            Input: "#000000", Border: "#2E2E2E", BorderStrong: "#4A4A4A", Divider: "#1E1E1E", Selection: "#292929",
            TextPrimary: "#FFFFFF", TextSecondary: "#DEDEDE", TextMuted: "#A3A3A3",
            Accent: "#FFFFFF", AccentText: "#FFFFFF", OnAccent: "#000000", FocusRing: "#FFFFFF",
            Success: "#BDBDBD", Warning: "#DEDEDE", Danger: "#FFFFFF",
            GradientMid: "#0A0A0A", ChatCardHover: "#1F1F1F",
            ComposerSurface: "#101010", ComposerBorder: "#383838", ComposerHover: "#1C1C1C", ComposerModel: "#A3A3A3",
            ControlHover: "#242424", ControlPressed: "#363636",
            IsMonochrome: true),
        new(
            Id: "hacker",
            Name: "Hacker",
            Description: "Classic terminal aesthetic with black surfaces, matrix rain and readable phosphor-green text.",
            IsLight: false,
            Ground: "#000000", Sidebar: "#000000", Surface: "#040805", Card: "#07100A", Raised: "#0C1A11",
            Input: "#050B07", Border: "#1C4A2A", BorderStrong: "#2B7A43", Divider: "#122A1A", Selection: "#0B3D1C",
            TextPrimary: "#D8FFE0", TextSecondary: "#9FD9AD", TextMuted: "#6FA981",
            Accent: "#00FF41", AccentText: "#7CFF9D", OnAccent: "#001A08", FocusRing: "#8CFFAB",
            Success: "#38E07B", Warning: "#F0C36A", Danger: "#FF6B5E",
            GradientMid: "#000000", ChatCardHover: "#0F2416",
            ComposerSurface: "#050B07", ComposerBorder: "#1D5C31", ComposerHover: "#0C2113", ComposerModel: "#7FB88E",
            ControlHover: "#10301C", ControlPressed: "#174026"),
        new(
            Id: "tokyo",
            Name: "Tokyo Night",
            Description: "Neon city nights on deep indigo with electric blue accents.",
            IsLight: false,
            Ground: "#1A1B26", Sidebar: "#16161E", Surface: "#1E1F2B", Card: "#24283B", Raised: "#292E42",
            Input: "#16161E", Border: "#2F354D", BorderStrong: "#414868", Divider: "#22253A", Selection: "#343A54",
            TextPrimary: "#C0CAF5", TextSecondary: "#A9B1D6", TextMuted: "#8A93B8",
            Accent: "#7AA2F7", AccentText: "#9DC1FF", OnAccent: "#0B1020", FocusRing: "#9DB8FF",
            Success: "#9ECE6A", Warning: "#E0AF68", Danger: "#F7768E",
            GradientMid: "#171822", ChatCardHover: "#2A2F45",
            ComposerSurface: "#1F2335", ComposerBorder: "#3B4261", ComposerHover: "#292E42", ComposerModel: "#8A93B8",
            ControlHover: "#2C3147", ControlPressed: "#363C56"),
        new(
            Id: "catppuccin",
            Name: "Catppuccin Mocha",
            Description: "Soft pastel mocha tones with lavender highlights.",
            IsLight: false,
            Ground: "#1E1E2E", Sidebar: "#181825", Surface: "#24243A", Card: "#2B2C3F", Raised: "#313244",
            Input: "#181825", Border: "#3A3C52", BorderStrong: "#45475A", Divider: "#292A3C", Selection: "#3A3D55",
            TextPrimary: "#CDD6F4", TextSecondary: "#B4BCD9", TextMuted: "#8C93B4",
            Accent: "#CBA6F7", AccentText: "#DCC4FF", OnAccent: "#1A1226", FocusRing: "#D7BCFF",
            Success: "#A6E3A1", Warning: "#F9E2AF", Danger: "#F38BA8",
            GradientMid: "#1B1B29", ChatCardHover: "#303146",
            ComposerSurface: "#262738", ComposerBorder: "#414358", ComposerHover: "#313244", ComposerModel: "#9399B2",
            ControlHover: "#35374C", ControlPressed: "#414358"),
        new(
            Id: "dracula",
            Name: "Dracula",
            Description: "Dark purple night with violet accents and vivid syntax colors.",
            IsLight: false,
            Ground: "#282A36", Sidebar: "#21222C", Surface: "#2C2E3C", Card: "#343746", Raised: "#44475A",
            Input: "#21222C", Border: "#4A4D62", BorderStrong: "#5C6080", Divider: "#30323F", Selection: "#44475A",
            TextPrimary: "#F8F8F2", TextSecondary: "#DADAE0", TextMuted: "#A4A8BC",
            Accent: "#BD93F9", AccentText: "#D7BFFF", OnAccent: "#17111F", FocusRing: "#D2B3FF",
            Success: "#50FA7B", Warning: "#F1FA8C", Danger: "#FF7A7A",
            GradientMid: "#242632", ChatCardHover: "#3C3F52",
            ComposerSurface: "#2E3040", ComposerBorder: "#4F5269", ComposerHover: "#3B3E50", ComposerModel: "#A4A8BC",
            ControlHover: "#3D4052", ControlPressed: "#494C63"),
        new(
            Id: "gruvbox",
            Name: "Gruvbox Dark",
            Description: "Warm retro earth tones on dark brown surfaces.",
            IsLight: false,
            Ground: "#282828", Sidebar: "#1D2021", Surface: "#32302F", Card: "#3C3836", Raised: "#504945",
            Input: "#1D2021", Border: "#504945", BorderStrong: "#665C54", Divider: "#3A3634", Selection: "#4B4540",
            TextPrimary: "#EBDBB2", TextSecondary: "#D5C4A1", TextMuted: "#B0A08B",
            Accent: "#FE8019", AccentText: "#FFA24D", OnAccent: "#1A0F04", FocusRing: "#FFA24D",
            Success: "#B8BB26", Warning: "#FABD2F", Danger: "#FF846E",
            GradientMid: "#252525", ChatCardHover: "#443F3C",
            ComposerSurface: "#34312F", ComposerBorder: "#5A5148", ComposerHover: "#45403C", ComposerModel: "#B1A28F",
            ControlHover: "#45403C", ControlPressed: "#524B45"),
        new(
            Id: "nord",
            Name: "Nord",
            Description: "Arctic blue-grey palette with frost accents.",
            IsLight: false,
            Ground: "#2E3440", Sidebar: "#272C36", Surface: "#333A46", Card: "#3B4252", Raised: "#434C5E",
            Input: "#272C36", Border: "#434C5E", BorderStrong: "#4C566A", Divider: "#353C49", Selection: "#434C5E",
            TextPrimary: "#E5E9F0", TextSecondary: "#C8D0DE", TextMuted: "#ACB6C8",
            Accent: "#88C0D0", AccentText: "#A9D6E0", OnAccent: "#0E1B1B", FocusRing: "#A3D9E3",
            Success: "#A3BE8C", Warning: "#EBCB8B", Danger: "#E3A0A8",
            GradientMid: "#2B303B", ChatCardHover: "#444D60",
            ComposerSurface: "#383F4D", ComposerBorder: "#4B5569", ComposerHover: "#434C5E", ComposerModel: "#ACB6C8",
            ControlHover: "#444D5F", ControlPressed: "#4E586D"),
        new(
            Id: "rosepine",
            Name: "Rosé Pine",
            Description: "Muted rose and lavender on deep midnight purple.",
            IsLight: false,
            Ground: "#191724", Sidebar: "#15131F", Surface: "#1F1D2E", Card: "#26233A", Raised: "#302D45",
            Input: "#15131F", Border: "#38354D", BorderStrong: "#524F67", Divider: "#282539", Selection: "#403D52",
            TextPrimary: "#E0DEF4", TextSecondary: "#C5C2DC", TextMuted: "#9793B0",
            Accent: "#C4A7E7", AccentText: "#DCCBF5", OnAccent: "#1B1429", FocusRing: "#D9C3F5",
            Success: "#6BB3C7", Warning: "#F6C177", Danger: "#EB6F92",
            GradientMid: "#171522", ChatCardHover: "#302D45",
            ComposerSurface: "#232134", ComposerBorder: "#403D52", ComposerHover: "#2E2B44", ComposerModel: "#9793B0",
            ControlHover: "#302D45", ControlPressed: "#3B3851"),
        new(
            Id: "solarized",
            Name: "Solarized Dark",
            Description: "Precision teal dark palette with warm gold accents.",
            IsLight: false,
            Ground: "#002B36", Sidebar: "#00212B", Surface: "#053540", Card: "#073642", Raised: "#0D4653",
            Input: "#00212B", Border: "#0F4B59", BorderStrong: "#1A6273", Divider: "#05323D", Selection: "#0F4B59",
            TextPrimary: "#C3D0D0", TextSecondary: "#A9BABA", TextMuted: "#8FA6AD",
            Accent: "#D9A51E", AccentText: "#EBC766", OnAccent: "#141000", FocusRing: "#EBC766",
            Success: "#A6B81F", Warning: "#D9A51E", Danger: "#F27A74",
            GradientMid: "#00252E", ChatCardHover: "#0B404D",
            ComposerSurface: "#053540", ComposerBorder: "#14505F", ComposerHover: "#0D4653", ComposerModel: "#9BB0B6",
            ControlHover: "#0C4250", ControlPressed: "#135162"),
        new(
            Id: "amber",
            Name: "Amber",
            Description: "Classic amber phosphor terminal on pure black.",
            IsLight: false,
            Ground: "#000000", Sidebar: "#000000", Surface: "#050505", Card: "#0A0A0A", Raised: "#121212",
            Input: "#000000", Border: "#4D2A00", BorderStrong: "#A85A00", Divider: "#241200", Selection: "#4A2A00",
            TextPrimary: "#FF8800", TextSecondary: "#E07A00", TextMuted: "#C26800",
            Accent: "#FF8800", AccentText: "#FFB366", OnAccent: "#000000", FocusRing: "#FFB366",
            Success: "#00CC66", Warning: "#FFAA00", Danger: "#FF3333",
            GradientMid: "#000000", ChatCardHover: "#1F1300",
            ComposerSurface: "#050505", ComposerBorder: "#4D2A00", ComposerHover: "#1A0E00", ComposerModel: "#C26800",
            ControlHover: "#3D2200", ControlPressed: "#5C3400"),
        new(
            Id: "cyan",
            Name: "Cyan",
            Description: "Glowing cyan terminal on pure black.",
            IsLight: false,
            Ground: "#000000", Sidebar: "#000000", Surface: "#050505", Card: "#0A0A0A", Raised: "#121212",
            Input: "#000000", Border: "#004A4A", BorderStrong: "#009999", Divider: "#002121", Selection: "#003B3B",
            TextPrimary: "#00BBBB", TextSecondary: "#00CCCC", TextMuted: "#009090",
            Accent: "#00DDDD", AccentText: "#66EEEE", OnAccent: "#000000", FocusRing: "#66EEEE",
            Success: "#00FF88", Warning: "#DDCC00", Danger: "#FF4444",
            GradientMid: "#000000", ChatCardHover: "#001A1A",
            ComposerSurface: "#050505", ComposerBorder: "#004A4A", ComposerHover: "#001A1A", ComposerModel: "#00A6A6",
            ControlHover: "#003B3B", ControlPressed: "#005B5B"),
        new(
            Id: "paper",
            Name: "Paper",
            Description: "Warm paper-white surfaces with terracotta accents.",
            IsLight: true,
            Ground: "#F7F3E8", Sidebar: "#EFEADC", Surface: "#FBF8F0", Card: "#FFFDF8", Raised: "#EFE8D8",
            Input: "#FFFDF8", Border: "#DCD4C1", BorderStrong: "#BFB49C", Divider: "#E7E0D0", Selection: "#EAE2CF",
            TextPrimary: "#2F2A23", TextSecondary: "#4A4238", TextMuted: "#6B6152",
            Accent: "#A05A2C", AccentText: "#8C4A1F", OnAccent: "#FFFFFF", FocusRing: "#8C4A1F",
            Success: "#2F7D4A", Warning: "#946200", Danger: "#B33630",
            GradientMid: "#F2EDE0", ChatCardHover: "#F1EBDD",
            ComposerSurface: "#FFFDF8", ComposerBorder: "#D3C9B4", ComposerHover: "#F4EFE3", ComposerModel: "#6B6152",
            ControlHover: "#EDE6D6", ControlPressed: "#E1D8C4"),
        new(
            Id: "solarized-light",
            Name: "Solarized Light",
            Description: "Precision light palette with soft cream paper and teal text.",
            IsLight: true,
            Ground: "#FDF6E3", Sidebar: "#F3ECD8", Surface: "#FFFBF0", Card: "#FFFEF8", Raised: "#EEE8D5",
            Input: "#FFFEF8", Border: "#D9D1B9", BorderStrong: "#BDB49A", Divider: "#E8E0C9", Selection: "#E6DFC6",
            TextPrimary: "#3F575E", TextSecondary: "#546B72", TextMuted: "#5A7077",
            Accent: "#8A6900", AccentText: "#745800", OnAccent: "#FFFFFF", FocusRing: "#745800",
            Success: "#5D740A", Warning: "#7C6200", Danger: "#C62B28",
            GradientMid: "#F2EDE0", ChatCardHover: "#F5EFDD",
            ComposerSurface: "#FFFEF8", ComposerBorder: "#D3CBB2", ComposerHover: "#F4EFE3", ComposerModel: "#5A7077",
            ControlHover: "#EDE6D6", ControlPressed: "#E1D8C4"),
        new(
            Id: "gruvbox-light",
            Name: "Gruvbox Light",
            Description: "Retro warm cream paper with earthy orange accents.",
            IsLight: true,
            Ground: "#FBF1C7", Sidebar: "#F4E9BB", Surface: "#FDF6D8", Card: "#FFFBE9", Raised: "#EBDBB2",
            Input: "#FFFBE9", Border: "#DCCF9F", BorderStrong: "#BDAE82", Divider: "#E9DDB5", Selection: "#EBDBB2",
            TextPrimary: "#3C3836", TextSecondary: "#504945", TextMuted: "#6C6350",
            Accent: "#AF3A03", AccentText: "#8A2D02", OnAccent: "#FFFFFF", FocusRing: "#8A2D02",
            Success: "#6B670B", Warning: "#8A5A0E", Danger: "#9D0006",
            GradientMid: "#F7ECC0", ChatCardHover: "#F5EBC4",
            ComposerSurface: "#FFFBE9", ComposerBorder: "#D5C79A", ComposerHover: "#F6EDCD", ComposerModel: "#6C6350",
            ControlHover: "#EDE1B8", ControlPressed: "#E0D3A8"),
        new(
            Id: "nord-light",
            Name: "Nord Light",
            Description: "Clean arctic palette with snow-white surfaces and frost blue accents.",
            IsLight: true,
            Ground: "#ECEFF4", Sidebar: "#E2E6EE", Surface: "#F4F6F9", Card: "#FBFCFD", Raised: "#E5E9F0",
            Input: "#FBFCFD", Border: "#CFD6E1", BorderStrong: "#AEB8C8", Divider: "#DDE2EA", Selection: "#DDE3EC",
            TextPrimary: "#2E3440", TextSecondary: "#4A5263", TextMuted: "#5E687A",
            Accent: "#476A97", AccentText: "#3B5B85", OnAccent: "#FFFFFF", FocusRing: "#3B5B85",
            Success: "#3F7430", Warning: "#856500", Danger: "#A94D57",
            GradientMid: "#E8ECF2", ChatCardHover: "#E6EAF2",
            ComposerSurface: "#FBFCFD", ComposerBorder: "#C6CEDA", ComposerHover: "#EDF0F5", ComposerModel: "#5E687A",
            ControlHover: "#DFE4EC", ControlPressed: "#D2D8E3"),
    ];

    private static readonly IReadOnlyList<ThemeOption> ThemeOptions = Definitions.Select(definition => new ThemeOption(definition)).ToArray();

    private static readonly InterfaceFontDefinition[] InterfaceFonts =
    [
        new("workbench", "Segoe UI Variable Text, Segoe UI", "Bahnschrift, Segoe UI Variable Display, Segoe UI"),
        new("classic", "Segoe UI", "Segoe UI"),
        new("mono", "Cascadia Mono, Consolas", "Cascadia Mono, Consolas"),
        new("serif", "Georgia, Cambria, Times New Roman", "Georgia, Cambria, Times New Roman"),
    ];

    private static readonly ConversationWidthDefinition[] ConversationWidths =
    [
        new("narrow", 640, 440),
        new("balanced", 880, 560),
        new("wide", 1080, 720),
        new("full", double.PositiveInfinity, 900),
    ];

    private static readonly (string Id, double Scale)[] TextSizes =
    [
        ("small", 0.9),
        ("default", 1.0),
        ("large", 1.12),
        ("xlarge", 1.25),
    ];

    public static bool CurrentIsLight { get; private set; }

    public static double CurrentScale { get; private set; } = 1.0;

    public IReadOnlyList<ThemeOption> Themes => ThemeOptions;

    public string CurrentThemeId { get; private set; } = AppSettingsDefaults.DefaultTheme;

    public string CurrentInterfaceFontId { get; private set; } = AppSettingsDefaults.DefaultInterfaceFont;

    public string CurrentConversationWidthId { get; private set; } = AppSettingsDefaults.DefaultConversationWidth;

    public string CurrentTextSizeId { get; private set; } = AppSettingsDefaults.DefaultTextSize;

    public string CurrentCodePreviewThemeId { get; private set; } = AppSettingsDefaults.DefaultCodePreviewTheme;

    public IReadOnlyList<CodePreviewThemeOption> CodePreviewThemes { get; } =
    [
        new("auto", "Match app theme", BuildCodePalette(Definitions[0], null, Hex("#E2A44C"), Hex("#EBD3AA"))),
        new("one-dark", "One Dark", BuildCodePalette(Definitions[0], "one-dark", default, default)),
        new("monokai", "Monokai", BuildCodePalette(Definitions[0], "monokai", default, default)),
        new("dracula", "Dracula", BuildCodePalette(Definitions[0], "dracula", default, default)),
        new("github-light", "GitHub Light", BuildCodePalette(Definitions[0], "github-light", default, default)),
    ];

    public bool CompactConversation { get; private set; }

    public bool ShowDraftingGrid { get; private set; } = true;

    public bool ReducedMotion { get; private set; }

    public bool IsLight => CurrentIsLight;

    /// <summary>Raised after appearance resources have been pushed into the application resources.</summary>
    public event EventHandler? ThemeChanged;

    /// <summary>Applies a theme id while keeping the current typography, layout and motion preferences.</summary>
    public void Apply(string? themeId) =>
        Apply(
            themeId,
            CurrentInterfaceFontId,
            CurrentConversationWidthId,
            CompactConversation,
            ShowDraftingGrid,
            ReducedMotion);

    /// <summary>Applies every persisted appearance preference.</summary>
    public void Apply(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Apply(
            settings.Theme,
            settings.InterfaceFont,
            settings.ConversationWidth,
            settings.CompactConversation,
            settings.ShowDraftingGrid,
            settings.ReducedMotion,
            settings.TextSize,
            settings.CodePreviewTheme);
    }

    /// <summary>Applies theme, interface typography, conversation layout and motion preferences together.</summary>
    public void Apply(
        string? themeId,
        string? interfaceFontId,
        string? conversationWidthId,
        bool compactConversation,
        bool showDraftingGrid,
        bool reducedMotion) =>
        Apply(themeId, interfaceFontId, conversationWidthId, compactConversation, showDraftingGrid, reducedMotion, CurrentTextSizeId, CurrentCodePreviewThemeId);

    /// <summary>Applies theme, typography, text size, code preview theme, layout and motion preferences together.</summary>
    public void Apply(
        string? themeId,
        string? interfaceFontId,
        string? conversationWidthId,
        bool compactConversation,
        bool showDraftingGrid,
        bool reducedMotion,
        string? textSizeId,
        string? codePreviewThemeId)
    {
        var definition = Find(themeId);
        var interfaceFont = FindInterfaceFont(interfaceFontId);
        var conversationWidth = FindConversationWidth(conversationWidthId);
        var normalizedTextSize = AppSettingsDefaults.NormalizeTextSize(textSizeId);
        var scale = TextSizes.FirstOrDefault(item => string.Equals(item.Id, normalizedTextSize, StringComparison.Ordinal)).Scale;
        if (scale <= 0)
        {
            normalizedTextSize = AppSettingsDefaults.DefaultTextSize;
            scale = 1.0;
        }

        var normalizedCodeTheme = AppSettingsDefaults.NormalizeCodePreviewTheme(codePreviewThemeId);
        if (!AppSettingsDefaults.IsKnownCodePreviewTheme(normalizedCodeTheme))
        {
            normalizedCodeTheme = AppSettingsDefaults.DefaultCodePreviewTheme;
        }

        CurrentThemeId = definition.Id;
        CurrentIsLight = definition.IsLight;
        CurrentInterfaceFontId = interfaceFont.Id;
        CurrentConversationWidthId = conversationWidth.Id;
        CurrentTextSizeId = normalizedTextSize;
        CurrentCodePreviewThemeId = normalizedCodeTheme;
        CurrentScale = scale;
        CompactConversation = compactConversation;
        ShowDraftingGrid = showDraftingGrid;
        ReducedMotion = reducedMotion;

        var palette = BuildPalette(definition);
        var resources = Application.Current?.Resources;
        if (resources is not null)
        {
            foreach (var (key, color) in palette)
            {
                SetBrushIfChanged(resources, key, color);
            }

            var gridLine = WithAlpha(palette["TextPrimaryBrush"], definition.IsLight ? (byte)0x14 : (byte)0x12);
            var gradientKey = $"{palette["BgBrush"]}|{Hex(definition.GradientMid)}";
            var gridKey = gridLine.ToString();
            if (resources["CanvasGradientBrush"] is null || !string.Equals(_appliedCanvasGradientKey, gradientKey, StringComparison.Ordinal))
            {
                resources["CanvasGradientBrush"] = CreateCanvasGradient(palette["BgBrush"], Hex(definition.GradientMid));
                _appliedCanvasGradientKey = gradientKey;
            }
            if (resources["DraftingGridBrush"] is null || !string.Equals(_appliedGridKey, gridKey, StringComparison.Ordinal))
            {
                resources["DraftingGridBrush"] = CreateDraftingGrid(gridLine);
                _appliedGridKey = gridKey;
            }

            var wallpaperInk = WithAlpha(palette["TextPrimaryBrush"], definition.IsLight ? (byte)0x1B : (byte)0x17);
            var wallpaperKey = wallpaperInk.ToString();
            if (resources["ChatWallpaperBrush"] is not DrawingBrush || !string.Equals(_appliedWallpaperKey, wallpaperKey, StringComparison.Ordinal))
            {
                resources["ChatWallpaperBrush"] = CreateChatWallpaper(wallpaperInk);
                _appliedWallpaperKey = wallpaperKey;
            }

            SetFontFamilyIfChanged(resources, "UiFont", interfaceFont.UiFamily);
            SetFontFamilyIfChanged(resources, "DisplayFont", interfaceFont.DisplayFamily);
            SetValueIfChanged(resources, "ConversationContentMaxWidth", conversationWidth.AssistantMaxWidth);
            SetValueIfChanged(resources, "UserBubbleMaxWidth", conversationWidth.UserBubbleMaxWidth);
            SetValueIfChanged(resources, "ChatMessageSpacing", compactConversation ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, 0, 24));
            SetValueIfChanged(resources, "ChatListPadding", compactConversation ? new Thickness(24, 16, 24, 16) : new Thickness(32, 26, 32, 24));
            SetValueIfChanged(resources, "DraftingGridOpacity", showDraftingGrid ? 0.32 : 0.0);
            SetValueIfChanged(resources, "AppLogoSource", definition.IsLight ? GetLogoImage(light: true) : GetLogoImage(light: false));
            if (resources["UiScaleTransform"] is not System.Windows.Media.ScaleTransform existingScale
                || existingScale.ScaleX != scale
                || existingScale.ScaleY != scale)
            {
                var uiScale = new System.Windows.Media.ScaleTransform(scale, scale);
                uiScale.Freeze();
                resources["UiScaleTransform"] = uiScale;
            }
        }

        var codeAccent = definition.IsMonochrome ? Hex("#E2A44C") : palette["AccentBrush"];
        var codeAccentText = definition.IsMonochrome ? Hex("#EBD3AA") : palette["AccentTextBrush"];
        var codePalette = BuildCodePalette(definition, normalizedCodeTheme == "auto" ? null : normalizedCodeTheme, codeAccent, codeAccentText);
        CodeTheme.Apply(codePalette);
        if (resources is not null)
        {
            SetBrushIfChanged(resources, "CodeSurfaceBrush", codePalette.Background);
            SetBrushIfChanged(resources, "CodeSampleBgBrush", codePalette.Background);
            SetBrushIfChanged(resources, "CodeSampleKeywordBrush", codePalette.Keyword);
            SetBrushIfChanged(resources, "CodeSampleStringBrush", codePalette.String);
            SetBrushIfChanged(resources, "CodeSampleTextBrush", codePalette.Plain);
            SetBrushIfChanged(resources, "CodeSampleCommentBrush", codePalette.Comment);
        }
        // Tool icons and syntax colors are part of the chat reading surface, so they stay color coded
        // even when the surrounding workspace uses the monochrome theme.
        ToolIconVisuals.SetTheme(definition.IsLight, monochrome: false);
        UpdateWindowChrome(palette["BgBrush"], palette["TextPrimaryBrush"]);
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    internal static Color Hex(string value, byte alpha = 0xFF)
    {
        var text = value.TrimStart('#');
        if (text.Length == 8)
        {
            return Color.FromArgb(
                byte.Parse(text.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber),
                byte.Parse(text.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber),
                byte.Parse(text.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber),
                byte.Parse(text.AsSpan(6, 2), System.Globalization.NumberStyles.HexNumber));
        }

        return Color.FromArgb(
            alpha,
            byte.Parse(text.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber),
            byte.Parse(text.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber),
            byte.Parse(text.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber));
    }

    private static ThemeDefinition Find(string? themeId)
    {
        var normalized = AppSettingsDefaults.NormalizeTheme(themeId);
        return Definitions.FirstOrDefault(definition => string.Equals(definition.Id, normalized, StringComparison.Ordinal))
            ?? Definitions[0];
    }

    private static InterfaceFontDefinition FindInterfaceFont(string? fontId)
    {
        var normalized = AppSettingsDefaults.NormalizeInterfaceFont(fontId);
        return InterfaceFonts.FirstOrDefault(font => string.Equals(font.Id, normalized, StringComparison.Ordinal))
            ?? InterfaceFonts[0];
    }

    private static ConversationWidthDefinition FindConversationWidth(string? widthId)
    {
        var normalized = AppSettingsDefaults.NormalizeConversationWidth(widthId);
        return ConversationWidths.FirstOrDefault(width => string.Equals(width.Id, normalized, StringComparison.Ordinal))
            ?? ConversationWidths[1];
    }

    private static Dictionary<string, Color> BuildPalette(ThemeDefinition d)
    {
        var ground = Hex(d.Ground);
        var primary = Hex(d.TextPrimary);
        var secondary = Hex(d.TextSecondary);
        var muted = Hex(d.TextMuted);
        var card = Hex(d.Card);
        var surface = Hex(d.Surface);
        var raised = Hex(d.Raised);
        var input = Hex(d.Input);
        var border = Hex(d.Border);
        var borderStrong = Hex(d.BorderStrong);
        var divider = Hex(d.Divider);
        var selection = Hex(d.Selection);
        var accent = Hex(d.Accent);
        var accentText = Hex(d.AccentText);
        var onAccent = Hex(d.OnAccent);
        var success = Hex(d.Success);
        var warning = Hex(d.Warning);
        var danger = Hex(d.Danger);
        var sidebar = Hex(d.Sidebar);
        var composerSurface = Hex(d.ComposerSurface);
        var composerBorder = Hex(d.ComposerBorder);
        var composerHover = Hex(d.ComposerHover);
        var composerModel = Hex(d.ComposerModel);
        var controlHover = Hex(d.ControlHover);
        var controlPressed = Hex(d.ControlPressed);
        // Chat keeps vivid semantic colors in every theme, including Black & White.
        var chatAccent = d.IsMonochrome ? Hex("#E2A44C") : accent;
        var chatAccentText = d.IsMonochrome ? Hex("#EBD3AA") : accentText;
        var chatSuccess = d.IsMonochrome ? Hex("#63D6A0") : success;
        var chatWarning = d.IsMonochrome ? Hex("#E7B55E") : warning;
        var chatDanger = d.IsMonochrome ? Hex("#F04E52") : danger;

        var palette = new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            ["BgBrush"] = ground,
            ["TitleBarBrush"] = ground,
            ["PanelBrush"] = surface,
            ["PanelAltBrush"] = card,
            ["PanelRaisedBrush"] = raised,
            ["HoverBrush"] = raised,
            ["ChatCardHoverBrush"] = Hex(d.ChatCardHover),
            ["ThoughtBackgroundBrush"] = d.IsLight ? Mix(ground, Colors.Black, 0.06) : Mix(ground, Colors.Black, 0.5),
            ["InputBrush"] = input,
            ["EditorBrush"] = input,
            ["BorderBrush"] = border,
            ["BorderStrongBrush"] = borderStrong,
            ["TextPrimaryBrush"] = primary,
            ["TextSecondaryBrush"] = secondary,
            ["TextMutedBrush"] = muted,
            ["AccentBrush"] = accent,
            ["AccentTextBrush"] = accentText,
            ["AccentSoftBrush"] = WithAlpha(accent, 0x26),
            ["AccentBorderBrush"] = WithAlpha(accent, 0x80),
            ["OnAccentBrush"] = onAccent,
            ["SuccessBrush"] = success,
            ["SuccessSoftBrush"] = WithAlpha(success, 0x26),
            ["SuccessBorderBrush"] = WithAlpha(success, 0x80),
            ["WarningBrush"] = warning,
            ["WarningSoftBrush"] = WithAlpha(warning, 0x26),
            ["WarningBorderBrush"] = WithAlpha(warning, 0x80),
            ["DangerBrush"] = danger,
            ["DangerSoftBrush"] = WithAlpha(danger, 0x26),
            ["DangerBorderBrush"] = WithAlpha(danger, 0x80),
            ["UserBubbleBrush"] = card,
            ["AssistantBubbleBrush"] = surface,
            ["SelectionBrush"] = selection,
            ["OverlayBrush"] = Color.FromArgb(0xB3, 0, 0, 0),
            ["ScrollThumbBrush"] = borderStrong,
            ["ScrollThumbHoverBrush"] = Mix(borderStrong, muted, 0.55),
            ["FocusRingBrush"] = Hex(d.FocusRing),
            ["ControlHoverBrush"] = controlHover,
            ["ControlPressedBrush"] = controlPressed,
            ["ToggleThumbBrush"] = d.IsLight ? Colors.White : primary,
            ["ToggleThumbOnBrush"] = d.IsLight ? Colors.White : onAccent,
            ["EmphasisHoverWashBrush"] = d.IsLight ? Color.FromArgb(0x0F, 0, 0, 0) : Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF),
            ["EmphasisPressedWashBrush"] = d.IsLight ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF),
            ["TileHoverOverlayBrush"] = d.IsLight ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF),
            ["OnScrimBrush"] = d.IsMonochrome ? primary : Color.FromRgb(0xF5, 0xF5, 0xF7),
            ["ImageBadgeBrush"] = Color.FromArgb(0xB3, 0, 0, 0),

            ["SettingsBackdropBrush"] = Color.FromArgb(d.IsLight ? (byte)0xA6 : (byte)0xD4, 0, 0, 0),
            ["SettingsShellBrush"] = surface,
            ["SettingsSidebarBrush"] = sidebar,
            ["SettingsContentBrush"] = ground,
            ["SettingsCardBrush"] = card,
            ["SettingsHoverBrush"] = raised,
            ["SettingsSelectedBrush"] = selection,
            ["SettingsBorderBrush"] = border,
            ["SettingsDividerBrush"] = divider,
            ["SettingsInputBrush"] = input,
            ["SettingsTextPrimaryBrush"] = primary,
            ["SettingsTextSecondaryBrush"] = secondary,
            ["SettingsTextMutedBrush"] = muted,
            ["SettingsAccentBrush"] = accent,
            ["SettingsAccentSoftBrush"] = WithAlpha(accent, 0x26),
            ["SettingsToggleOffBrush"] = borderStrong,
            ["SettingsSuccessBrush"] = success,
            ["SettingsSuccessSoftBrush"] = WithAlpha(success, 0x26),
            ["SettingsDangerBrush"] = danger,
            ["SettingsDangerSoftBrush"] = WithAlpha(danger, 0x26),

            ["AccentBlueBrush"] = accent,
            ["StatusSuccessBrush"] = chatSuccess,
            ["StatusErrorBrush"] = chatDanger,
            ["ChatAccentBrush"] = chatAccent,
            ["ChatAccentTextBrush"] = chatAccentText,
            ["ChatAccentSoftBrush"] = WithAlpha(chatAccent, 0x26),
            ["ChatAccentBorderBrush"] = WithAlpha(chatAccent, 0x80),
            ["ChatSuccessBrush"] = chatSuccess,
            ["ChatSuccessSoftBrush"] = WithAlpha(chatSuccess, 0x26),
            ["ChatSuccessBorderBrush"] = WithAlpha(chatSuccess, 0x80),
            ["ChatWarningBrush"] = chatWarning,
            ["ChatDangerBrush"] = chatDanger,
            ["ChatDangerSoftBrush"] = WithAlpha(chatDanger, 0x26),
            ["ChatDangerBorderBrush"] = WithAlpha(chatDanger, 0x80),
            ["ChatDiffAddedBrush"] = chatSuccess,
            ["ChatDiffRemovedBrush"] = chatDanger,
            ["ChatDiffAddedBackgroundBrush"] = WithAlpha(chatSuccess, 0x2E),
            ["ChatDiffRemovedBackgroundBrush"] = WithAlpha(chatDanger, 0x2E),
            ["ChatDiffHunkBackgroundBrush"] = WithAlpha(chatAccent, 0x24),
            ["ChatCanvasBrush"] = ground,
            ["ChatCardBrush"] = card,
            ["ChatBorderBrush"] = border,
            ["ChatThoughtBrush"] = muted,
            ["ComposerSurfaceBrush"] = composerSurface,
            ["ComposerBorderBrush"] = composerBorder,
            ["ComposerHoverBrush"] = composerHover,
            ["ComposerModelBrush"] = composerModel,
            ["DiffAddedBrush"] = success,
            ["DiffRemovedBrush"] = danger,
        };

        return palette;
    }

    private static CodePalette BuildCodePalette(ThemeDefinition d, string? presetId, Color accent, Color accentText)
    {
        if (!string.IsNullOrEmpty(presetId))
        {
            return BuildPresetCodePalette(presetId);
        }

        if (d.IsLight)
        {
            return new CodePalette
            {
                Plain = Hex("#24292F"),
                Keyword = Hex("#9A3412"),
                String = Hex("#1A7F37"),
                Comment = Hex("#6E7781"),
                Number = Hex("#0550AE"),
                Type = Hex("#1F2328"),
                Function = Hex("#8250DF"),
                Member = Hex("#953800"),
                DiffAdded = Hex(d.Success),
                DiffRemoved = Hex(d.Danger),
                DiffHeader = accentText,
                Gutter = Hex("#8C959F"),
                Header = Hex("#24292F"),
                Background = Hex("#F6F7F9"),
                Border = Hex("#D0D7DE"),
                HeaderBackground = Hex("#ECEEF1"),
                HighlightLine = WithAlpha(accent, 0x1F),
                PathForeground = accentText,
                PathBackground = Hex("#FDF0E1"),
                InlineCodeForeground = Hex("#24292F"),
                InlineCodeBackground = Hex("#EDEFF2"),
                EditorBackground = Hex("#FFFFFF"),
                EditorToolbarBackground = Hex("#F3F4F6"),
                EditorGutterBackground = Hex("#F6F7F9"),
                EditorForeground = Hex("#24292F"),
                Selection = Hex("#DCE3EA"),
                Accent = accent,
            };
        }

        return new CodePalette
        {
            Plain = Hex("#E8E8EE"),
            Keyword = Hex("#F0BE6A"),
            String = Hex("#8FD6AE"),
            Comment = Hex("#8A9490"),
            Number = Hex("#F09A7E"),
            Type = Hex("#F5F5F7"),
            Function = Hex("#E4C989"),
            Member = Hex("#A8C7D9"),
            DiffAdded = Hex(d.Success),
            DiffRemoved = Hex(d.Danger),
            DiffHeader = accent,
            Gutter = Hex("#6F737C"),
            Header = Hex("#F1C77C"),
            Background = Hex("#0C0C0F"),
            Border = Hex("#2A2A31"),
            HeaderBackground = Hex("#14141A"),
            HighlightLine = WithAlpha(accent, 0x26),
            PathForeground = accentText,
            PathBackground = Mix(Hex("#0C0C0F"), accent, 0.18),
            InlineCodeForeground = Hex("#E8E8EE"),
            InlineCodeBackground = Hex("#1E1E25"),
            EditorBackground = Hex("#050506"),
            EditorToolbarBackground = Hex("#0A0A0C"),
            EditorGutterBackground = Hex("#08080A"),
            EditorForeground = Hex("#E8E8EE"),
            Selection = Hex("#2B2B33"),
            Accent = accent,
        };
    }

    private static CodePalette BuildPresetCodePalette(string presetId)
    {
        if (presetId == "github-light")
        {
            var lightBg = Hex("#FFFFFF");
            return new CodePalette
            {
                Plain = Hex("#1F2328"), Keyword = Hex("#CF222E"), String = Hex("#0A3069"), Comment = Hex("#656D76"),
                Number = Hex("#0550AE"), Type = Hex("#953800"), Function = Hex("#8250DF"), Member = Hex("#0550AE"),
                DiffAdded = Hex("#116329"), DiffRemoved = Hex("#A40E26"), DiffHeader = Hex("#6639BA"),
                Gutter = Hex("#8C959F"), Header = Hex("#1F2328"), Background = lightBg, Border = Hex("#D0D7DE"),
                HeaderBackground = Hex("#F6F8FA"), HighlightLine = Color.FromArgb(0x26, 0xCF, 0x22, 0x2E),
                PathForeground = Hex("#0550AE"), PathBackground = Hex("#EEF4FF"),
                InlineCodeForeground = Hex("#1F2328"), InlineCodeBackground = Hex("#EFF1F3"),
                EditorBackground = lightBg, EditorToolbarBackground = Hex("#F6F8FA"), EditorGutterBackground = Hex("#F6F8FA"),
                EditorForeground = Hex("#1F2328"), Selection = Hex("#D8DEE4"), Accent = Hex("#0969DA"),
            };
        }

        var (bgHex, hdrHex, bdrHex, plain, keyword, str, comment, number, type, func, member, gutter, added, removed, diffHdr) =
            presetId == "monokai"
                ? ("#272822", "#1E1F1A", "#49483E", "#F8F8F2", "#F92672", "#A6E22E", "#75715E", "#AE81FF", "#66D9EF", "#A6E22E", "#FD971F", "#90908A", "#A6E22E", "#F92672", "#E6DB74")
                : presetId == "dracula"
                    ? ("#282A36", "#21222C", "#44475A", "#F8F8F2", "#FF79C6", "#F1FA8C", "#6272A4", "#BD93F9", "#8BE9FD", "#50FA7B", "#FFB86C", "#6272A4", "#50FA7B", "#FF5555", "#BD93F9")
                    : ("#282C34", "#21252B", "#3E4451", "#ABB2BF", "#C678DD", "#98C379", "#5C6370", "#D19A66", "#E5C07B", "#61AFEF", "#E06C75", "#495162", "#98C379", "#E06C75", "#61AFEF");

        var bg = Hex(bgHex);
        var accent = Hex(keyword);
        return new CodePalette
        {
            Plain = Hex(plain), Keyword = Hex(keyword), String = Hex(str), Comment = Hex(comment),
            Number = Hex(number), Type = Hex(type), Function = Hex(func), Member = Hex(member),
            DiffAdded = Hex(added), DiffRemoved = Hex(removed), DiffHeader = Hex(diffHdr),
            Gutter = Hex(gutter), Header = Hex(plain), Background = bg, Border = Hex(bdrHex),
            HeaderBackground = Hex(hdrHex), HighlightLine = WithAlpha(accent, 0x2E),
            PathForeground = Hex(func), PathBackground = Mix(bg, Hex(func), 0.18),
            InlineCodeForeground = Hex(plain), InlineCodeBackground = Mix(bg, Hex(plain), 0.08),
            EditorBackground = bg, EditorToolbarBackground = Hex(hdrHex), EditorGutterBackground = Hex(hdrHex),
            EditorForeground = Hex(plain), Selection = Mix(bg, Hex(plain), 0.18), Accent = accent,
        };
    }

    private string? _appliedCanvasGradientKey;
    private string? _appliedGridKey;
    private string? _appliedWallpaperKey;

    private static void SetBrushIfChanged(System.Windows.ResourceDictionary resources, string key, Color color)
    {
        if (resources[key] is SolidColorBrush existing && existing.Color == color)
        {
            return;
        }
        resources[key] = CreateBrush(color);
    }

    private static void SetFontFamilyIfChanged(System.Windows.ResourceDictionary resources, string key, string family)
    {
        if (resources[key] is FontFamily existing && string.Equals(existing.Source, family, StringComparison.Ordinal))
        {
            return;
        }
        resources[key] = new FontFamily(family);
    }

    private ImageSource? _darkLogoImage;
    private ImageSource? _lightLogoImage;

    private ImageSource GetLogoImage(bool light)
    {
        if (light && _lightLogoImage is not null)
        {
            return _lightLogoImage;
        }
        if (!light && _darkLogoImage is not null)
        {
            return _darkLogoImage;
        }

        var file = light ? "MOSMOSLogoBlack.png" : "MOSMOSLogo.png";
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri($"pack://application:,,,/MOSMOS;component/Assets/{file}");
        bitmap.EndInit();
        bitmap.Freeze();
        if (light)
        {
            _lightLogoImage = bitmap;
        }
        else
        {
            _darkLogoImage = bitmap;
        }
        return bitmap;
    }

    private static void SetValueIfChanged(System.Windows.ResourceDictionary resources, string key, object value)
    {
        if (Equals(resources[key], value))
        {
            return;
        }
        resources[key] = value;
    }

    private static SolidColorBrush CreateBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateCanvasGradient(Color ground, Color mid)
    {
        var gradient = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        gradient.GradientStops.Add(new GradientStop(ground, 0));
        gradient.GradientStops.Add(new GradientStop(mid, 0.62));
        gradient.GradientStops.Add(new GradientStop(ground, 1));
        gradient.Freeze();
        return gradient;
    }

    private static DrawingBrush CreateDraftingGrid(Color line)
    {
        var pen = new Pen(CreateBrush(line), 1);
        pen.Freeze();
        var geometry = new GeometryGroup();
        geometry.Children.Add(new LineGeometry(new Point(0, 0), new Point(32, 0)));
        geometry.Children.Add(new LineGeometry(new Point(0, 0), new Point(0, 32)));
        geometry.Freeze();
        var drawing = new GeometryDrawing(Brushes.Transparent, pen, geometry);
        drawing.Freeze();
        var grid = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 32, 32),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 32, 32),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
        };
        grid.Freeze();
        return grid;
    }

    private static DrawingBrush CreateChatWallpaper(Color ink)
    {
        var pen = new Pen(CreateBrush(ink), 1.45)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        pen.Freeze();

        var geometries = new List<Geometry>();
        void Place(Geometry geo, double x, double y, double angle)
        {
            geo = geo.Clone();
            geo.Transform = new TransformGroup
            {
                Children =
                {
                    new RotateTransform(angle, 10, 10),
                    new TranslateTransform(x, y),
                },
            };
            geometries.Add(geo);
        }

        const string star = "M10,1 L12.4,7 L19,7.4 L13.9,11.6 L15.5,18 L10,14.4 L4.5,18 L6.1,11.6 L1,7.4 L7.6,7 Z";
        const string heart = "M10,17 C4,12 1,9 1,5.8 C1,3 3.2,1.5 5.4,1.5 C7.4,1.5 8.9,2.8 10,4.4 C11.1,2.8 12.6,1.5 14.6,1.5 C16.8,1.5 19,3 19,5.8 C19,9 16,12 10,17 Z";
        const string cat = "M4,8 L3,2 L8,5 C9.3,4.5 10.7,4.5 12,5 L17,2 L16,8 C18,11 17,16.5 10,16.5 C3,16.5 2,11 4,8 Z M6.5,10.5 L6.6,10.5 M13.4,10.5 L13.5,10.5 M8.5,13.2 Q10,14.5 11.5,13.2";
        const string cup = "M4,7 H14 V12 C14,15 12,16.5 9,16.5 C6,16.5 4,15 4,12 Z M14,8 H16 C18.2,8 18.2,12 16,12 H14 M3,19 H15 M7,3 C7,4.3 8.5,4.3 8.5,5.6";
        const string moon = "M13.5,2 C7.5,2.5 3,7.5 4.5,12.8 C6,18 12.5,19.5 17,15.2 C11.8,16 7.5,12.5 7.5,8 C7.5,5 10,3 13.5,2 Z";
        const string sparkle = "M10,1 C10.8,7 13,9.2 19,10 C13,10.8 10.8,13 10,19 C9.2,13 7,10.8 1,10 C7,9.2 9.2,7 10,1 Z";
        const string leaf = "M4,16 C3,8 9,3 17,3 C17,11 12,17 4,16 Z M4,16 L13,7";
        const string plane = "M2,10 L18,2 L13,18 L9,12 Z M9,12 L18,2";
        const string bolt = "M11,1 L4,11 H10 L8,19 L16,8 H10 Z";
        const string cloud = "M6,16 C3,16 2,13 3.5,11.5 C3,9 5.5,7 8,7.5 C9,4 14,3.5 15.5,7 C18,7 19,10 17.5,12 C18.5,14.5 16,16 13,16 Z";
        const string flower = "M10,10 C5,2 15,2 10,10 C18,5 18,15 10,10 C15,18 5,18 10,10 C2,15 2,5 10,10 Z";

        var pawGroup = new GeometryGroup();
        foreach (var (cx, cy) in new[] { (4.5, 5.0), (8.3, 2.8), (12.1, 2.8), (15.9, 5.0) })
        {
            pawGroup.Children.Add(new EllipseGeometry(new Point(cx, cy), 1.8, 1.8));
        }
        pawGroup.Children.Add(Geometry.Parse("M5,15 C4,11 7,8.5 10,8.5 C13,8.5 16,11 15,15 C14,17 12,17 10,16 C8,17 6,17 5,15 Z"));

        Place(Geometry.Parse(star), 20, 22, -16);
        Place(Geometry.Parse(heart), 82, 16, 18);
        Place(Geometry.Parse(cat), 142, 28, -10);
        Place(Geometry.Parse(moon), 204, 24, 28);
        Place(Geometry.Parse(cup), 46, 82, -22);
        Place(Geometry.Parse(sparkle), 112, 86, 12);
        Place(Geometry.Parse(leaf), 174, 82, -30);
        Place(Geometry.Parse(plane), 224, 98, 20);
        Place(Geometry.Parse(heart), 12, 148, 25);
        Place(Geometry.Parse(bolt), 72, 150, -14);
        Place(Geometry.Parse(cloud), 130, 146, 8);
        Place(Geometry.Parse(flower), 196, 148, -24);
        Place(pawGroup, 178, 196, 24);
        Place(Geometry.Parse(star), 110, 208, 32);
        Place(Geometry.Parse(cat), 44, 204, 16);

        var group = new GeometryGroup { Children = new GeometryCollection(geometries) };
        group.Freeze();
        var drawing = new GeometryDrawing(null, pen, group);
        drawing.Freeze();
        var tile = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 260, 250),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 260, 250),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
        };
        tile.Freeze();
        return tile;
    }

    private static void UpdateWindowChrome(Color ground, Color text)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        foreach (Window window in app.Windows)
        {
            DarkTitleBar.Apply(window, dark: !CurrentIsLight, captionColor: ground, textColor: text);
        }
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Mix(Color from, Color to, double amount)
    {
        byte Lerp(byte a, byte b) => (byte)Math.Round(a + ((b - a) * amount));
        return Color.FromRgb(Lerp(from.R, to.R), Lerp(from.G, to.G), Lerp(from.B, to.B));
    }
}
