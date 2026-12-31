using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using MOSMOS.Desktop.Services;

namespace MOSMOS.Desktop;

internal static class DarkTitleBar
{
    public static int Apply(Window window, bool? dark = null, Color? captionColor = null, Color? textColor = null)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return 0;
        }

        // DWMWA_USE_IMMERSIVE_DARK_MODE is 20 on current Windows 10/11 builds and was 19 on early Windows 10 builds.
        var enabled = (dark ?? !ThemeService.CurrentIsLight) ? 1 : 0;
        var result = DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
        if (result != 0)
        {
            result = DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
        }

        // DWMWA_CAPTION_COLOR (35) and DWMWA_TEXT_COLOR (36) are Windows 11 only; unsupported builds ignore them.
        if (captionColor is { } caption)
        {
            var colorRef = ToColorRef(caption);
            DwmSetWindowAttribute(handle, 35, ref colorRef, sizeof(int));
        }

        if (textColor is { } text)
        {
            var colorRef = ToColorRef(text);
            DwmSetWindowAttribute(handle, 36, ref colorRef, sizeof(int));
        }

        return result;
    }

    private static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int attributeValue, int attributeSize);
}
