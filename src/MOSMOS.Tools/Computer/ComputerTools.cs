using System.Globalization;
using System.Text;
using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools.Computer;

/// <summary>Shared argument helpers for desktop tools: window handles, region rectangles, and unsupported-platform results.</summary>
public abstract class ComputerToolBase(IComputerAutomation automation) : ToolBase
{
    private const int MaxRegionCoordinate = 100_000;

    protected IComputerAutomation Automation { get; } = automation;

    protected bool EnsureSupported(out ToolResult failure)
    {
        if (Automation.IsSupported)
        {
            failure = null!;
            return true;
        }

        failure = ToolResult.Fail("computer_unsupported", Automation.UnsupportedMessage);
        return false;
    }

    protected static bool TryGetHandle(JsonElement arguments, string name, bool required, out long? handle, out string? error)
    {
        handle = null;
        error = null;
        if (!arguments.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                error = $"Argument '{name}' is required. Use list_windows to find the window handle.";
                return false;
            }

            return true;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var numeric))
        {
            handle = numeric;
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString()?.Trim() ?? string.Empty;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            {
                handle = hex;
                return true;
            }

            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decimalValue))
            {
                handle = decimalValue;
                return true;
            }

            error = $"Argument '{name}' must be a window handle from list_windows (a decimal number or a hex string such as 0x1A2B4C).";
            return false;
        }

        error = $"Argument '{name}' must be a window handle from list_windows (a decimal number or a hex string such as 0x1A2B4C).";
        return false;
    }

    protected static bool TryReadRequiredInt(JsonElement element, string name, out int value, out string? error)
    {
        value = 0;
        error = null;
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.Number
            || !property.TryGetInt32(out value))
        {
            error = $"'{name}' must be an integer.";
            return false;
        }

        return true;
    }

    protected static bool IsValidRegionCoordinate(int value) =>
        value is >= -MaxRegionCoordinate and <= MaxRegionCoordinate;

    protected static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}

public sealed class CaptureScreenTool(IComputerAutomation automation) : ComputerToolBase(automation)
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "window_handle", "region" };
    private static readonly HashSet<string> AllowedRegionProperties = new(StringComparer.Ordinal) { "x", "y", "width", "height" };

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "capture_screen",
        Description = "Take a screenshot of the primary screen, a rectangle region, or a specific window and attach it to your context as an image so you can see the current UI. The image is also saved under .mosmos/screenshots/. Use after launching or changing an app to verify the visible result. Viewing pixels requires a vision-capable model; otherwise use get_ui_tree.",
        ParametersSchemaJson = """
            {"type":"object","properties":{
            "window_handle":{"type":"integer","description":"Window handle from list_windows to capture that window instead of the primary screen (hex strings like 0x1A2B also accepted)"},
            "region":{"type":"object","description":"Rectangle in physical screen pixels to capture instead of the primary screen",
            "properties":{"x":{"type":"integer"},"y":{"type":"integer"},"width":{"type":"integer"},"height":{"type":"integer"}},
            "required":["x","y","width","height"],"additionalProperties":false}},
            "additionalProperties":false}
            """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (!TryGetHandle(arguments, "window_handle", false, out var handle, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (handle is <= 0)
        {
            return ToolArgumentValidationResult.Invalid("'window_handle' must be a positive handle returned by list_windows.");
        }

        var hasRegion = arguments.TryGetProperty("region", out var region) && region.ValueKind != JsonValueKind.Null;
        if (hasRegion)
        {
            if (region.ValueKind != JsonValueKind.Object)
            {
                return ToolArgumentValidationResult.Invalid("'region' must be an object with integer x, y, width and height.");
            }

            foreach (var property in region.EnumerateObject())
            {
                if (!AllowedRegionProperties.Contains(property.Name))
                {
                    return ToolArgumentValidationResult.Invalid($"Unknown region property '{property.Name}'. Allowed: x, y, width, height.");
                }
            }

            if (!TryReadRequiredInt(region, "x", out var x, out error)
                || !TryReadRequiredInt(region, "y", out var y, out error)
                || !TryReadRequiredInt(region, "width", out var width, out error)
                || !TryReadRequiredInt(region, "height", out var height, out error))
            {
                return ToolArgumentValidationResult.Invalid(error!);
            }

            if (!IsValidRegionCoordinate(x) || !IsValidRegionCoordinate(y)
                || width is < 1 or > 8192 || height is < 1 or > 8192)
            {
                return ToolArgumentValidationResult.Invalid("region must have x and y within ±100000 and width and height between 1 and 8192 pixels.");
            }
        }

        if (handle is not null && hasRegion)
        {
            return ToolArgumentValidationResult.Invalid("Pass either 'window_handle' or 'region', not both.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (!EnsureSupported(out var unsupported))
        {
            return Task.FromResult(unsupported);
        }

        long? handle = null;
        int? x = null, y = null, width = null, height = null;
        if (arguments.TryGetProperty("window_handle", out _))
        {
            TryGetHandle(arguments, "window_handle", false, out handle, out _);
        }

        if (arguments.TryGetProperty("region", out var region) && region.ValueKind == JsonValueKind.Object)
        {
            TryReadRequiredInt(region, "x", out var rx, out _);
            TryReadRequiredInt(region, "y", out var ry, out _);
            TryReadRequiredInt(region, "width", out var rw, out _);
            TryReadRequiredInt(region, "height", out var rh, out _);
            x = rx;
            y = ry;
            width = rw;
            height = rh;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var capture = Automation.CaptureScreen(new ScreenCaptureRequest(x, y, width, height, handle));
            var relativePath = SaveScreenshot(context.WorkspaceRoot, capture.ImageBytes);
            var resized = capture.Width != capture.SourceWidth || capture.Height != capture.SourceHeight;
            var size = resized
                ? $"downscaled to {capture.Width}x{capture.Height} px from {capture.SourceWidth}x{capture.SourceHeight}"
                : $"{capture.Width}x{capture.Height} px";
            var content = $"Captured {capture.TargetDescription} ({size}). Saved as {relativePath}. The screenshot is attached to your context as an image."
                + (resized ? " Small UI text may be hard to read after downscaling; capture a region or window for detail." : string.Empty);
            var attachment = new ImageAttachment(capture.MediaType, Convert.ToBase64String(capture.ImageBytes), relativePath);
            return Task.FromResult(ToolResult.Ok(content, $"Captured {capture.Width}x{capture.Height} px → {relativePath}", [attachment]));
        }
        catch (ComputerAutomationException ex)
        {
            return Task.FromResult(ToolResult.Fail("capture_failed", ex.Message));
        }
    }

    private static string SaveScreenshot(string workspaceRoot, byte[] imageBytes)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ComputerAutomationException("No workspace path is available to save the screenshot.");
        }

        var directory = Path.Combine(workspaceRoot, ".mosmos", "screenshots");
        Directory.CreateDirectory(directory);
        var fileName = $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss-fff}.jpg";
        var fullPath = Path.Combine(directory, fileName);
        File.WriteAllBytes(fullPath, imageBytes);
        PruneOldScreenshots(directory, keep: 40);
        return ".mosmos/screenshots/" + fileName;
    }

    private static void PruneOldScreenshots(string directory, int keep)
    {
        try
        {
            foreach (var file in new DirectoryInfo(directory).GetFiles("screenshot-*.jpg").OrderByDescending(file => file.Name).Skip(keep))
            {
                file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retention is best effort; the fresh screenshot is already saved.
        }
    }
}

public sealed class ListWindowsTool(IComputerAutomation automation) : ComputerToolBase(automation)
{
    public override ToolDefinition Definition { get; } = new()
    {
        Name = "list_windows",
        Description = "List visible top-level desktop windows with their handles, process names, titles, bounds in physical screen pixels, and which one is foreground. Use a handle with activate_window, get_ui_tree, or capture_screen.",
        ParametersSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments) =>
        arguments.EnumerateObject().Any()
            ? ToolArgumentValidationResult.Invalid("list_windows takes no arguments.")
            : ToolArgumentValidationResult.Valid;

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (!EnsureSupported(out var unsupported))
        {
            return Task.FromResult(unsupported);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var windows = Automation.ListWindows();
            if (windows.Count == 0)
            {
                return Task.FromResult(ToolResult.Ok("No visible top-level windows with a title were found.", "No windows found"));
            }

            var builder = new StringBuilder();
            builder.AppendLine($"Visible top-level windows in z-order ({windows.Count}):");
            foreach (var window in windows)
            {
                builder.Append("  handle=").Append($"0x{window.Handle:X}")
                    .Append("  ").Append(window.ProcessName.Length > 0 ? window.ProcessName : "?")
                    .Append("  \"").Append(Clip(window.Title, 100)).Append('"')
                    .Append($"  [{window.X},{window.Y} {window.Width}x{window.Height}]");
                if (window.IsForeground)
                {
                    builder.Append("  (foreground)");
                }

                builder.AppendLine();
            }

            builder.Append("Use a handle with activate_window, get_ui_tree, or capture_screen. Coordinates are physical screen pixels.");
            return Task.FromResult(ToolResult.Ok(builder.ToString(), $"{windows.Count} visible window(s)"));
        }
        catch (ComputerAutomationException ex)
        {
            return Task.FromResult(ToolResult.Fail("computer_error", ex.Message));
        }
    }
}

public sealed class GetUiTreeTool(IComputerAutomation automation) : ComputerToolBase(automation)
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "window_handle", "max_depth", "max_elements", "filter",
    };

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "get_ui_tree",
        Description = "Read the UI Automation tree of a window (or the desktop): control type, name, automation id, bounds in physical screen pixels, and enabled/offscreen state, indented by depth. Prefer this over guessing pixel coordinates: find a control by name or automation id, then use its bounds with mouse_click. Use filter to narrow large trees.",
        ParametersSchemaJson = """
            {"type":"object","properties":{
            "window_handle":{"type":"integer","description":"Window handle from list_windows; omit to read the whole desktop (hex strings like 0x1A2B also accepted)"},
            "max_depth":{"type":"integer","minimum":1,"maximum":10,"description":"How many child levels to descend (default 5)"},
            "max_elements":{"type":"integer","minimum":1,"maximum":300,"description":"Maximum elements to return (default 100)"},
            "filter":{"type":"string","description":"Case-insensitive substring; only matching lines are returned"}},
            "additionalProperties":false}
            """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (!TryGetHandle(arguments, "window_handle", false, out var handle, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (handle is <= 0)
        {
            return ToolArgumentValidationResult.Invalid("'window_handle' must be a positive handle returned by list_windows.");
        }

        if (!args.TryGetInt("max_depth", 5, out var maxDepth, out error) || maxDepth is < 1 or > 10)
        {
            return ToolArgumentValidationResult.Invalid(error ?? "'max_depth' must be between 1 and 10.");
        }

        if (!args.TryGetInt("max_elements", 100, out var maxElements, out error) || maxElements is < 1 or > 300)
        {
            return ToolArgumentValidationResult.Invalid(error ?? "'max_elements' must be between 1 and 300.");
        }

        if (!args.TryGetString("filter", out var filter, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (filter is not null && filter.Length > 100)
        {
            return ToolArgumentValidationResult.Invalid("'filter' must be 100 characters or fewer.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (!EnsureSupported(out var unsupported))
        {
            return Task.FromResult(unsupported);
        }

        TryGetHandle(arguments, "window_handle", false, out var handle, out _);
        var args = new JsonArguments(arguments);
        args.TryGetInt("max_depth", 5, out var maxDepth, out _);
        args.TryGetInt("max_elements", 100, out var maxElements, out _);
        args.TryGetString("filter", out var filter, out _);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = Automation.ReadUiTree(new UiTreeRequest(handle, maxDepth, maxElements, string.IsNullOrWhiteSpace(filter) ? null : filter.Trim()));
            return Task.FromResult(ToolResult.Ok(result.Text, $"UI tree: {result.ElementCount} element(s) from {result.TargetDescription}"));
        }
        catch (ComputerAutomationException ex)
        {
            return Task.FromResult(ToolResult.Fail("computer_error", ex.Message));
        }
    }
}

public sealed class ActivateWindowTool(IComputerAutomation automation) : ComputerToolBase(automation)
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "window_handle" };

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "activate_window",
        Description = "Bring a desktop window to the foreground and restore it if minimized. Requires user approval. Use a handle from list_windows, then capture_screen or get_ui_tree to confirm it is in front.",
        ParametersSchemaJson = """{"type":"object","properties":{"window_handle":{"type":"integer","description":"Window handle from list_windows (hex strings like 0x1A2B also accepted)"}},"required":["window_handle"],"additionalProperties":false}""",
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (!TryGetHandle(arguments, "window_handle", true, out var handle, out error) || handle is <= 0)
        {
            return ToolArgumentValidationResult.Invalid(error ?? "'window_handle' must be a positive handle returned by list_windows.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (!EnsureSupported(out var unsupported))
        {
            return Task.FromResult(unsupported);
        }

        TryGetHandle(arguments, "window_handle", true, out var handle, out _);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Automation.ActivateWindow(handle!.Value);
            return Task.FromResult(ToolResult.Ok($"Activated window 0x{handle.Value:X}; it is now the foreground window.", $"Activated window 0x{handle.Value:X}"));
        }
        catch (ComputerAutomationException ex)
        {
            return Task.FromResult(ToolResult.Fail("computer_error", ex.Message));
        }
    }
}

public sealed class MouseClickTool(IComputerAutomation automation) : ComputerToolBase(automation)
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "x", "y", "button", "clicks" };

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "mouse_click",
        Description = "Move the real mouse pointer to screen pixel coordinates (x, y) and click. Requires user approval for every call. Prefer keyboard shortcuts, or pick coordinates from get_ui_tree control bounds or list_windows window bounds instead of guessing.",
        ParametersSchemaJson = """
            {"type":"object","properties":{
            "x":{"type":"integer","description":"Horizontal position in physical screen pixels"},
            "y":{"type":"integer","description":"Vertical position in physical screen pixels"},
            "button":{"type":"string","enum":["left","right","middle"],"description":"Mouse button (default left)"},
            "clicks":{"type":"integer","minimum":1,"maximum":3,"description":"Number of clicks (default 1)"}},
            "required":["x","y"],"additionalProperties":false}
            """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (!TryReadRequiredInt(arguments, "x", out var x, out error) || !TryReadRequiredInt(arguments, "y", out var y, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (!IsValidRegionCoordinate(x) || !IsValidRegionCoordinate(y))
        {
            return ToolArgumentValidationResult.Invalid("'x' and 'y' must be within ±100000 physical screen pixels.");
        }

        if (!args.TryGetString("button", out var button, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (button is not null && button.Trim().ToLowerInvariant() is not ("left" or "right" or "middle"))
        {
            return ToolArgumentValidationResult.Invalid("'button' must be 'left', 'right', or 'middle'.");
        }

        if (!args.TryGetInt("clicks", 1, out var clicks, out error) || clicks is < 1 or > 3)
        {
            return ToolArgumentValidationResult.Invalid(error ?? "'clicks' must be between 1 and 3.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (!EnsureSupported(out var unsupported))
        {
            return Task.FromResult(unsupported);
        }

        TryReadRequiredInt(arguments, "x", out var x, out _);
        TryReadRequiredInt(arguments, "y", out var y, out _);
        var args = new JsonArguments(arguments);
        args.TryGetString("button", out var button, out _);
        args.TryGetInt("clicks", 1, out var clicks, out _);
        var normalizedButton = (button ?? "left").Trim().ToLowerInvariant();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Automation.Click(x, y, normalizedButton, clicks);
            return Task.FromResult(ToolResult.Ok(
                $"Clicked the {normalizedButton} mouse button at ({x}, {y}) {clicks} time(s) in physical screen pixels. Re-check the result with capture_screen or get_ui_tree.",
                $"Clicked {normalizedButton} at ({x},{y})"));
        }
        catch (ComputerAutomationException ex)
        {
            return Task.FromResult(ToolResult.Fail("computer_error", ex.Message));
        }
    }
}

public sealed class TypeTextTool(IComputerAutomation automation) : ComputerToolBase(automation)
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "text" };

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "type_text",
        Description = "Type text into the currently focused control using Unicode keyboard input. Requires user approval for every call. Click or activate the target field first; do not type secrets, passwords, or payment details.",
        ParametersSchemaJson = """{"type":"object","properties":{"text":{"type":"string","description":"Text to type (1-4000 characters)"}},"required":["text"],"additionalProperties":false}""",
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error) || !args.TryGetString("text", out var text, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (string.IsNullOrEmpty(text) || text.Length > 4000)
        {
            return ToolArgumentValidationResult.Invalid("'text' must contain 1 to 4000 characters.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (!EnsureSupported(out var unsupported))
        {
            return Task.FromResult(unsupported);
        }

        var text = arguments.GetProperty("text").GetString()!;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Automation.TypeText(text);
            return Task.FromResult(ToolResult.Ok(
                $"Typed {text.Length} character(s) into the focused control.",
                $"Typed {text.Length} character(s)"));
        }
        catch (ComputerAutomationException ex)
        {
            return Task.FromResult(ToolResult.Fail("computer_error", ex.Message));
        }
    }
}

public sealed class KeyPressTool(IComputerAutomation automation) : ComputerToolBase(automation)
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "keys", "repeat" };

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "key_press",
        Description = "Press one keyboard chord (for example [\"ctrl\",\"s\"] or [\"enter\"]) in the foreground window. Requires user approval for every call. Supported key names: a-z, 0-9, f1-f24, ctrl, shift, alt, win, enter, tab, esc, space, backspace, delete, insert, home, end, pageup, pagedown, up, down, left, right, capslock, printscreen, minus, equals, comma, period, slash, backslash, semicolon, quote, backtick, leftbracket, rightbracket.",
        ParametersSchemaJson = """
            {"type":"object","properties":{
            "keys":{"type":"array","minItems":1,"maxItems":6,"items":{"type":"string"},"description":"Key names held together as one chord, for example [\"ctrl\",\"shift\",\"s\"]"},
            "repeat":{"type":"integer","minimum":1,"maximum":10,"description":"How many times to press the chord (default 1)"}},
            "required":["keys"],"additionalProperties":false}
            """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (!arguments.TryGetProperty("keys", out var keys)
            || keys.ValueKind != JsonValueKind.Array
            || keys.GetArrayLength() is < 1 or > ComputerKeys.MaximumKeysPerChord)
        {
            return ToolArgumentValidationResult.Invalid($"'keys' must be an array of 1 to {ComputerKeys.MaximumKeysPerChord} key names forming one chord.");
        }

        foreach (var key in keys.EnumerateArray())
        {
            if (key.ValueKind != JsonValueKind.String)
            {
                return ToolArgumentValidationResult.Invalid("Each entry in 'keys' must be a string key name.");
            }

            if (!ComputerKeys.TryNormalize(key.GetString(), out _, out var keyError))
            {
                return ToolArgumentValidationResult.Invalid($"{keyError} Supported key names: {ComputerKeys.SupportedNames}.");
            }
        }

        if (!args.TryGetInt("repeat", 1, out var repeat, out error) || repeat is < 1 or > 10)
        {
            return ToolArgumentValidationResult.Invalid(error ?? "'repeat' must be between 1 and 10.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (!EnsureSupported(out var unsupported))
        {
            return Task.FromResult(unsupported);
        }

        var keys = new List<string>();
        foreach (var key in arguments.GetProperty("keys").EnumerateArray())
        {
            ComputerKeys.TryNormalize(key.GetString(), out var normalized, out _);
            keys.Add(normalized);
        }

        var args = new JsonArguments(arguments);
        args.TryGetInt("repeat", 1, out var repeat, out _);
        var chord = string.Join('+', keys);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Automation.PressKeys(keys, repeat);
            return Task.FromResult(ToolResult.Ok(
                $"Pressed {chord} ({repeat} time(s)) in the foreground window.",
                $"Pressed {chord}"));
        }
        catch (ComputerAutomationException ex)
        {
            return Task.FromResult(ToolResult.Fail("computer_error", ex.Message));
        }
    }
}
