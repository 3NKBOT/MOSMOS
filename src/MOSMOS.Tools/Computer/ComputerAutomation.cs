using System.Globalization;

namespace MOSMOS.Tools.Computer;

/// <summary>Expected desktop-automation failure that tools map into a structured, model-readable result.</summary>
public sealed class ComputerAutomationException(string message) : Exception(message);

public sealed record ScreenCaptureRequest(int? X, int? Y, int? Width, int? Height, long? WindowHandle);

public sealed record ScreenCapture(
    byte[] ImageBytes,
    string MediaType,
    int Width,
    int Height,
    int SourceWidth,
    int SourceHeight,
    string TargetDescription);

public sealed record ComputerWindow(
    long Handle,
    string Title,
    string ProcessName,
    int X,
    int Y,
    int Width,
    int Height,
    bool IsForeground);

public sealed record UiTreeRequest(long? WindowHandle, int MaxDepth, int MaxElements, string? Filter);

public sealed record UiTreeResult(string Text, int ElementCount, bool Truncated, string TargetDescription);

/// <summary>
/// Platform boundary for desktop observation and input. The Windows implementation drives the real screen, keyboard,
/// and mouse; tests substitute a fake.
/// </summary>
public interface IComputerAutomation
{
    bool IsSupported { get; }

    string UnsupportedMessage { get; }

    ScreenCapture CaptureScreen(ScreenCaptureRequest request);

    IReadOnlyList<ComputerWindow> ListWindows();

    UiTreeResult ReadUiTree(UiTreeRequest request);

    void ActivateWindow(long windowHandle);

    void Click(int x, int y, string button, int clickCount);

    void TypeText(string text);

    void PressKeys(IReadOnlyList<string> keys, int repeat);
}

/// <summary>Key-name catalog shared by key_press argument validation and the Windows SendInput driver.</summary>
public static class ComputerKeys
{
    public const int MaximumKeysPerChord = 6;

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["control"] = "ctrl",
        ["escape"] = "esc",
        ["return"] = "enter",
        ["del"] = "delete",
        ["ins"] = "insert",
        ["pgup"] = "pageup",
        ["pgdn"] = "pagedown",
        ["lwin"] = "win",
        ["rwin"] = "win",
        ["windows"] = "win",
        ["cmd"] = "win",
        ["meta"] = "win",
        ["option"] = "alt",
        ["bs"] = "backspace",
        ["bksp"] = "backspace",
        ["prtsc"] = "printscreen",
        ["print"] = "printscreen",
    };

    private static readonly Dictionary<string, ushort> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x0D,
        ["tab"] = 0x09,
        ["esc"] = 0x1B,
        ["space"] = 0x20,
        ["backspace"] = 0x08,
        ["delete"] = 0x2E,
        ["insert"] = 0x2D,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pageup"] = 0x21,
        ["pagedown"] = 0x22,
        ["up"] = 0x26,
        ["down"] = 0x28,
        ["left"] = 0x25,
        ["right"] = 0x27,
        ["ctrl"] = 0x11,
        ["shift"] = 0x10,
        ["alt"] = 0x12,
        ["win"] = 0x5B,
        ["capslock"] = 0x14,
        ["numlock"] = 0x90,
        ["scrolllock"] = 0x91,
        ["printscreen"] = 0x2C,
        ["pause"] = 0x13,
        ["minus"] = 0xBD,
        ["equals"] = 0xBB,
        ["comma"] = 0xBC,
        ["period"] = 0xBE,
        ["slash"] = 0xBF,
        ["backslash"] = 0xDC,
        ["semicolon"] = 0xBA,
        ["quote"] = 0xDE,
        ["backtick"] = 0xC0,
        ["leftbracket"] = 0xDB,
        ["rightbracket"] = 0xDD,
    };

    private static readonly HashSet<string> ExtendedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "delete", "insert", "home", "end", "pageup", "pagedown",
        "up", "down", "left", "right", "win", "printscreen",
    };

    /// <summary>Names accepted in a key_press chord, for tool descriptions and validation errors.</summary>
    public const string SupportedNames =
        "a-z, 0-9, f1-f24, ctrl, shift, alt, win, enter, tab, esc, space, backspace, delete, insert, home, end, " +
        "pageup, pagedown, up, down, left, right, capslock, printscreen, minus, equals, comma, period, slash, " +
        "backslash, semicolon, quote, backtick, leftbracket, rightbracket";

    public static bool TryNormalize(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            error = "Key names cannot be empty.";
            return false;
        }

        var lower = trimmed.ToLowerInvariant();
        if (Aliases.TryGetValue(lower, out var alias))
        {
            lower = alias;
        }

        if (TryResolve(lower, out _, out _))
        {
            normalized = lower;
            return true;
        }

        error = $"Unknown key name '{trimmed}'.";
        return false;
    }

    public static bool TryResolve(string normalized, out ushort virtualKey, out bool extended)
    {
        virtualKey = 0;
        extended = false;
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        if (NamedKeys.TryGetValue(normalized, out virtualKey))
        {
            extended = ExtendedKeys.Contains(normalized);
            return true;
        }

        if (normalized.Length == 1)
        {
            var upper = char.ToUpperInvariant(normalized[0]);
            if (upper is >= 'A' and <= 'Z')
            {
                virtualKey = upper;
                return true;
            }

            if (upper is >= '0' and <= '9')
            {
                virtualKey = upper;
                return true;
            }

            return false;
        }

        if (normalized[0] == 'f'
            && normalized.Length <= 3
            && int.TryParse(normalized.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var functionNumber)
            && functionNumber is >= 1 and <= 24)
        {
            virtualKey = (ushort)(0x70 + functionNumber - 1);
            return true;
        }

        return false;
    }
}
