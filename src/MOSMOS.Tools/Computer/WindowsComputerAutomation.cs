using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Interop.UIAutomationClient;

namespace MOSMOS.Tools.Computer;

/// <summary>
/// Windows desktop automation: GDI screen capture (System.Drawing), window enumeration and SendInput keyboard/mouse
/// synthesis (user32 P/Invoke), and UI Automation tree reads (Interop.UIAutomationClient).
/// </summary>
public sealed class WindowsComputerAutomation : IComputerAutomation
{
    private const int MaxWindowCount = 100;
    private const int MaxImageDimension = 1280;
    private const int MaxImageBytes = 4_500_000;
    private static readonly int[] JpegQualities = [82, 68, 55];

    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExAppWindow = 0x00040000;

    private const int SwShow = 5;
    private const int SwRestore = 9;

    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventVirtualDesk = 0x4000;
    private const uint MouseEventAbsolute = 0x8000;

    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;
    private const uint MapVkToVsc = 0;

    static WindowsComputerAutomation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            // Best effort: make coordinates and captures use physical pixels on scaled displays. If the host process
            // already set a different awareness, Windows rejects the change and the call is a no-op.
            SetProcessDpiAwarenessContext(new IntPtr(-4));
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // Best-effort DPI setup: older Windows builds may lack this entry point; capture still works on the default awareness.
        }
    }

    public bool IsSupported => OperatingSystem.IsWindows();

    public string UnsupportedMessage => "Desktop capture and input are only supported on Windows.";

    public ScreenCapture CaptureScreen(ScreenCaptureRequest request)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1))
        {
            throw new ComputerAutomationException(UnsupportedMessage);
        }

        var (virtualX, virtualY, virtualWidth, virtualHeight) = GetVirtualScreen();
        Rectangle bounds;
        string target;
        if (request.WindowHandle is { } handle)
        {
            var hwnd = new IntPtr(handle);
            if (!IsWindow(hwnd))
            {
                throw new ComputerAutomationException($"Window handle {FormatHandle(handle)} was not found. Call list_windows for current handles.");
            }

            if (IsIconic(hwnd))
            {
                throw new ComputerAutomationException($"Window {FormatHandle(handle)} is minimized. Call activate_window first, then capture it again.");
            }

            if (!GetWindowRect(hwnd, out var rect))
            {
                throw new ComputerAutomationException($"The bounds of window {FormatHandle(handle)} could not be read.");
            }

            bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            if (bounds.Width < 1 || bounds.Height < 1)
            {
                throw new ComputerAutomationException($"Window {FormatHandle(handle)} has no visible area.");
            }

            target = $"window {FormatHandle(handle)} ({bounds.Width}x{bounds.Height} at {bounds.X},{bounds.Y})";
        }
        else if (request.X is { } regionX && request.Y is { } regionY && request.Width is { } regionWidth && request.Height is { } regionHeight)
        {
            bounds = new Rectangle(regionX, regionY, regionWidth, regionHeight);
            target = $"region ({regionX},{regionY}) {regionWidth}x{regionHeight}";
        }
        else
        {
            bounds = new Rectangle(0, 0, GetSystemMetrics(SmCxScreen), GetSystemMetrics(SmCyScreen));
            if (bounds.Width < 1 || bounds.Height < 1)
            {
                throw new ComputerAutomationException("The primary screen size could not be determined. The session may have no interactive desktop.");
            }

            target = $"primary screen ({bounds.Width}x{bounds.Height})";
        }

        if (bounds.Width < 1 || bounds.Height < 1 || bounds.Width > 8192 || bounds.Height > 8192)
        {
            throw new ComputerAutomationException("The capture area must be between 1x1 and 8192x8192 pixels.");
        }

        if (bounds.X < virtualX || bounds.Y < virtualY
            || bounds.Right > virtualX + virtualWidth || bounds.Bottom > virtualY + virtualHeight)
        {
            throw new ComputerAutomationException(
                $"The capture area ({bounds.X},{bounds.Y}) {bounds.Width}x{bounds.Height} is outside the desktop ({virtualX},{virtualY}) {virtualWidth}x{virtualHeight}. Coordinates are physical screen pixels.");
        }

        try
        {
            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
            }

            var (bytes, width, height) = EncodeJpeg(bitmap);
            return new ScreenCapture(bytes, "image/jpeg", width, height, bounds.Width, bounds.Height, target);
        }
        catch (ExternalException ex)
        {
            throw new ComputerAutomationException(
                $"The screen could not be captured: {ex.Message} The desktop may be locked, or the capture area may cross unavailable display areas.");
        }
    }

    public IReadOnlyList<ComputerWindow> ListWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new ComputerAutomationException(UnsupportedMessage);
        }

        var foreground = GetForegroundWindow();
        var windows = new List<ComputerWindow>();
        EnumWindows((hwnd, _) =>
        {
            if (windows.Count >= MaxWindowCount)
            {
                return false;
            }

            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            var extendedStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            if ((extendedStyle & WsExToolWindow) != 0 && (extendedStyle & WsExAppWindow) == 0)
            {
                return true;
            }

            var title = ReadWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            if (!GetWindowRect(hwnd, out var rect))
            {
                return true;
            }

            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width < 1 || height < 1)
            {
                return true;
            }

            windows.Add(new ComputerWindow(
                hwnd.ToInt64(),
                title,
                ReadProcessName(hwnd),
                rect.Left,
                rect.Top,
                width,
                height,
                hwnd == foreground));
            return true;
        }, IntPtr.Zero);

        return windows;
    }

    public UiTreeResult ReadUiTree(UiTreeRequest request)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new ComputerAutomationException(UnsupportedMessage);
        }

        CUIAutomation automation;
        try
        {
            automation = new CUIAutomation();
        }
        catch (COMException ex)
        {
            throw new ComputerAutomationException($"Windows UI Automation could not be initialized: {ex.Message}");
        }

        IUIAutomationElement root;
        string target;
        if (request.WindowHandle is { } handle)
        {
            var hwnd = new IntPtr(handle);
            if (!IsWindow(hwnd))
            {
                throw new ComputerAutomationException($"Window handle {FormatHandle(handle)} was not found. Call list_windows for current handles.");
            }

            root = automation.ElementFromHandle(hwnd)
                ?? throw new ComputerAutomationException($"UI Automation could not read window {FormatHandle(handle)}. It may be closing or use a framework without UI Automation support.");
            target = $"window {FormatHandle(handle)}";
        }
        else
        {
            root = automation.GetRootElement();
            target = "desktop";
        }

        var walker = automation.ControlViewWalker;
        var filter = request.Filter?.Trim();
        var hasFilter = !string.IsNullOrEmpty(filter);
        var lines = new List<string>();
        var truncated = false;

        void Walk(IUIAutomationElement parent, int depth)
        {
            IUIAutomationElement child;
            try
            {
                child = walker.GetFirstChildElement(parent);
            }
            catch (Exception ex) when (IsUiAutomationFailure(ex))
            {
                return;
            }

            while (child is not null)
            {
                if (lines.Count >= request.MaxElements)
                {
                    truncated = true;
                    return;
                }

                string? line = null;
                var hasIdentity = false;
                try
                {
                    var typeName = ControlTypeName(child.CurrentControlType);
                    var name = (child.CurrentName ?? string.Empty).ReplaceLineEndings(" ").Trim();
                    var automationId = (child.CurrentAutomationId ?? string.Empty).ReplaceLineEndings(" ").Trim();
                    var rect = child.CurrentBoundingRectangle;
                    var width = rect.right - rect.left;
                    var height = rect.bottom - rect.top;
                    var state = new StringBuilder();
                    if (child.CurrentIsEnabled == 0)
                    {
                        state.Append(" disabled");
                    }

                    if (child.CurrentIsOffscreen != 0)
                    {
                        state.Append(" offscreen");
                    }

                    hasIdentity = name.Length > 0 || automationId.Length > 0;
                    var idPart = automationId.Length > 0 ? $" id={automationId}" : string.Empty;
                    var namePart = name.Length > 0 ? $" \"{Clip(name, 80)}\"" : string.Empty;
                    line = $"{typeName}{namePart}{idPart} [{rect.left},{rect.top} {width}x{height}]{state}";
                }
                catch (Exception ex) when (IsUiAutomationFailure(ex))
                {
                    line = null;
                }

                if (line is not null)
                {
                    var matches = !hasFilter || line.Contains(filter!, StringComparison.OrdinalIgnoreCase);
                    if (matches && (hasIdentity || hasFilter))
                    {
                        lines.Add(new string(' ', Math.Min(depth, 12) * 2) + line);
                    }
                }

                if (depth < request.MaxDepth)
                {
                    Walk(child, depth + 1);
                }

                if (lines.Count >= request.MaxElements)
                {
                    truncated = true;
                    return;
                }

                try
                {
                    child = walker.GetNextSiblingElement(child);
                }
                catch (Exception ex) when (IsUiAutomationFailure(ex))
                {
                    break;
                }
            }
        }

        Walk(root, 0);

        var header = new StringBuilder();
        header.AppendLine($"UI Automation tree for {target}: {lines.Count} element(s) shown"
            + (truncated ? $" (truncated at {request.MaxElements}; raise max_elements, lower max_depth, or use filter)" : string.Empty)
            + ". Coordinates are physical screen pixels of the element bounds.");
        header.AppendJoin('\n', lines);
        if (lines.Count == 0)
        {
            header.Append(hasFilter
                ? "No element matched the filter. Remove or broaden the filter, or raise max_depth."
                : "No named controls were found at this depth. Raise max_depth or capture the window to inspect it visually.");
        }

        return new UiTreeResult(header.ToString(), lines.Count, truncated, target);
    }

    public void ActivateWindow(long windowHandle)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new ComputerAutomationException(UnsupportedMessage);
        }

        var hwnd = new IntPtr(windowHandle);
        if (!IsWindow(hwnd))
        {
            throw new ComputerAutomationException($"Window handle {FormatHandle(windowHandle)} was not found. Call list_windows for current handles.");
        }

        ShowWindow(hwnd, IsIconic(hwnd) ? SwRestore : SwShow);
        BringWindowToTop(hwnd);
        var foreground = SetForegroundWindow(hwnd);
        if (!foreground && GetForegroundWindow() != hwnd)
        {
            // The foreground lock rejects SetForegroundWindow from a background process; briefly attach to the
            // current foreground thread's input queue and retry, which Windows allows for user-visible activation.
            var currentForeground = GetForegroundWindow();
            var foregroundThread = currentForeground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(currentForeground, out _);
            var currentThread = GetCurrentThreadId();
            var attached = foregroundThread != 0 && foregroundThread != currentThread
                && AttachThreadInput(currentThread, foregroundThread, true);
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(currentThread, foregroundThread, false);
                }
            }
        }

        Thread.Sleep(150);
        if (GetForegroundWindow() != hwnd)
        {
            throw new ComputerAutomationException(
                $"Window {FormatHandle(windowHandle)} could not be brought to the foreground; another window or a foreground lock is blocking activation.");
        }
    }

    public void Click(int x, int y, string button, int clickCount)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new ComputerAutomationException(UnsupportedMessage);
        }

        var (virtualX, virtualY, virtualWidth, virtualHeight) = GetVirtualScreen();
        if (x < virtualX || y < virtualY || x >= virtualX + virtualWidth || y >= virtualY + virtualHeight)
        {
            throw new ComputerAutomationException(
                $"Point ({x},{y}) is outside the desktop ({virtualX},{virtualY}) {virtualWidth}x{virtualHeight}. Coordinates are physical screen pixels from list_windows, get_ui_tree, or capture_screen.");
        }

        var (downFlag, upFlag) = button switch
        {
            "right" => (MouseEventRightDown, MouseEventRightUp),
            "middle" => (MouseEventMiddleDown, MouseEventMiddleUp),
            _ => (MouseEventLeftDown, MouseEventLeftUp),
        };

        var normalizedX = (int)Math.Round((x - virtualX) * 65535.0 / Math.Max(1, virtualWidth - 1));
        var normalizedY = (int)Math.Round((y - virtualY) * 65535.0 / Math.Max(1, virtualHeight - 1));
        var move = new INPUT
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MOUSEINPUT
                {
                    dx = normalizedX,
                    dy = normalizedY,
                    dwFlags = MouseEventMove | MouseEventAbsolute | MouseEventVirtualDesk,
                },
            },
        };
        SendInputs(move);
        Thread.Sleep(40);

        for (var click = 0; click < clickCount; click++)
        {
            SendInputs(CreateMouseButton(downFlag), CreateMouseButton(upFlag));
            Thread.Sleep(click + 1 < clickCount ? 90 : 40);
        }
    }

    public void TypeText(string text)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new ComputerAutomationException(UnsupportedMessage);
        }

        const int chunkSize = 32;
        var index = 0;
        while (index < text.Length)
        {
            var count = Math.Min(chunkSize, text.Length - index);
            var inputs = new INPUT[count * 2];
            for (var offset = 0; offset < count; offset++)
            {
                var scan = (ushort)text[index + offset];
                inputs[offset * 2] = CreateUnicodeKey(scan, keyUp: false);
                inputs[offset * 2 + 1] = CreateUnicodeKey(scan, keyUp: true);
            }

            SendInputs(inputs);
            index += count;
            Thread.Sleep(15);
        }
    }

    public void PressKeys(IReadOnlyList<string> keys, int repeat)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new ComputerAutomationException(UnsupportedMessage);
        }

        var resolved = new (ushort VirtualKey, bool Extended)[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            if (!ComputerKeys.TryResolve(keys[i], out var virtualKey, out var extended))
            {
                throw new ComputerAutomationException($"Unknown key name '{keys[i]}'.");
            }

            resolved[i] = (virtualKey, extended);
        }

        for (var iteration = 0; iteration < repeat; iteration++)
        {
            var downs = resolved.Select(key => CreateVirtualKey(key.VirtualKey, key.Extended, keyUp: false)).ToArray();
            SendInputs(downs);
            Thread.Sleep(25);
            var ups = new INPUT[resolved.Length];
            for (var i = 0; i < resolved.Length; i++)
            {
                var key = resolved[resolved.Length - 1 - i];
                ups[i] = CreateVirtualKey(key.VirtualKey, key.Extended, keyUp: true);
            }

            SendInputs(ups);
            if (iteration + 1 < repeat)
            {
                Thread.Sleep(60);
            }
        }
    }

    [SupportedOSPlatform("windows6.1")]
    private static ImageCodecInfo FindJpegEncoder() =>
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(codec => codec.FormatID == ImageFormat.Jpeg.Guid)
        ?? throw new ComputerAutomationException("No JPEG encoder is available on this system.");

    [SupportedOSPlatform("windows6.1")]
    private static (byte[] Bytes, int Width, int Height) EncodeJpeg(Bitmap source)
    {
        var encoder = FindJpegEncoder();
        var scale = Math.Min(1.0, (double)MaxImageDimension / Math.Max(source.Width, source.Height));
        for (var attempt = 0; attempt < JpegQualities.Length; attempt++)
        {
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
            Bitmap? resized = null;
            try
            {
                var bitmap = width == source.Width && height == source.Height
                    ? source
                    : resized = Resize(source, width, height);
                using var stream = new MemoryStream();
                var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)JpegQualities[attempt]);
                bitmap.Save(stream, encoder, parameters);
                if (stream.Length <= MaxImageBytes)
                {
                    return (stream.ToArray(), bitmap.Width, bitmap.Height);
                }
            }
            finally
            {
                resized?.Dispose();
            }

            scale *= 0.7;
        }

        throw new ComputerAutomationException("The screenshot could not be encoded within the 5 MB image limit.");
    }

    [SupportedOSPlatform("windows6.1")]
    private static Bitmap Resize(Bitmap source, int width, int height)
    {
        var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(result);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.SmoothingMode = SmoothingMode.HighQuality;
        graphics.DrawImage(source, new Rectangle(0, 0, width, height));
        return result;
    }

    private static INPUT CreateMouseButton(uint flag) => new()
    {
        Type = InputMouse,
        Union = new InputUnion { Mouse = new MOUSEINPUT { dwFlags = flag } },
    };

    private static INPUT CreateUnicodeKey(ushort scanCode, bool keyUp) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KEYBDINPUT
            {
                wVk = 0,
                wScan = scanCode,
                dwFlags = KeyEventUnicode | (keyUp ? KeyEventKeyUp : 0),
            },
        },
    };

    private static INPUT CreateVirtualKey(ushort virtualKey, bool extended, bool keyUp) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KEYBDINPUT
            {
                wVk = virtualKey,
                wScan = (ushort)MapVirtualKey(virtualKey, MapVkToVsc),
                dwFlags = (extended ? KeyEventExtendedKey : 0) | (keyUp ? KeyEventKeyUp : 0),
            },
        },
    };

    private static void SendInputs(params INPUT[] inputs)
    {
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            var error = Marshal.GetLastWin32Error();
            throw new ComputerAutomationException(
                $"Windows rejected synthesized input (SendInput returned {sent} of {inputs.Length}, error {error}). The desktop may be locked or the session may not be interactive.");
        }
    }

    private static (int X, int Y, int Width, int Height) GetVirtualScreen() =>
        (GetSystemMetrics(SmXVirtualScreen), GetSystemMetrics(SmYVirtualScreen),
         GetSystemMetrics(SmCxVirtualScreen), GetSystemMetrics(SmCyVirtualScreen));

    private static string ReadWindowTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(length + 1);
        GetWindowText(hwnd, builder, builder.Capacity);
        return builder.ToString().ReplaceLineEndings(" ").Trim();
    }

    private static string ReadProcessName(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out var processId);
            if (processId == 0)
            {
                return string.Empty;
            }

            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }

    private static string ControlTypeName(int controlType) => controlType switch
    {
        50000 => "Button",
        50001 => "Calendar",
        50002 => "CheckBox",
        50003 => "ComboBox",
        50004 => "Edit",
        50005 => "Hyperlink",
        50006 => "Image",
        50007 => "ListItem",
        50008 => "List",
        50009 => "Menu",
        50010 => "MenuBar",
        50011 => "MenuItem",
        50012 => "ProgressBar",
        50013 => "RadioButton",
        50014 => "ScrollBar",
        50015 => "Slider",
        50016 => "Spinner",
        50017 => "StatusBar",
        50018 => "Tab",
        50019 => "TabItem",
        50020 => "Text",
        50021 => "ToolBar",
        50022 => "ToolTip",
        50023 => "Tree",
        50024 => "TreeItem",
        50025 => "Custom",
        50026 => "Group",
        50027 => "Thumb",
        50028 => "DataGrid",
        50029 => "DataItem",
        50030 => "Document",
        50031 => "SplitButton",
        50032 => "Window",
        50033 => "Pane",
        50034 => "Header",
        50035 => "HeaderItem",
        50036 => "Table",
        50037 => "TitleBar",
        50038 => "Separator",
        50039 => "SemanticZoom",
        50040 => "AppBar",
        _ => "Element",
    };

    private static bool IsUiAutomationFailure(Exception ex) =>
        ex is COMException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or NotSupportedException;

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";

    private static string FormatHandle(long handle) => $"0x{handle:X}";

    private static IntPtr GetWindowLongPtr(IntPtr hwnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : GetWindowLong32(hwnd, index);

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT Mouse;

        [FieldOffset(0)]
        public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
}
