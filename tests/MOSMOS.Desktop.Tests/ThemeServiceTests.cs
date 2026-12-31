using System.Windows.Media;
using MOSMOS.Desktop.Services;

namespace MOSMOS.Desktop.Tests;

public sealed class ThemeServiceTests
{
    [Fact]
    public void Hex_ParsesSixDigitColor_WithRequestedAlpha()
    {
        Color color = ThemeService.Hex("#E2A44C");

        Assert.Equal((byte)0xFF, color.A);
        Assert.Equal((byte)0xE2, color.R);
        Assert.Equal((byte)0xA4, color.G);
        Assert.Equal((byte)0x4C, color.B);
    }

    [Fact]
    public void Hex_ParsesEightDigitColor_IgnoringDefaultAlpha()
    {
        Color color = ThemeService.Hex("80112233", 0x00);

        Assert.Equal((byte)0x80, color.A);
        Assert.Equal((byte)0x11, color.R);
        Assert.Equal((byte)0x22, color.G);
        Assert.Equal((byte)0x33, color.B);
    }

    [Fact]
    public void Hex_AppliesExplicitAlpha_ToSixDigitColor()
    {
        Color color = ThemeService.Hex("112233", 0x7F);

        Assert.Equal((byte)0x7F, color.A);
        Assert.Equal((byte)0x11, color.R);
        Assert.Equal((byte)0x22, color.G);
        Assert.Equal((byte)0x33, color.B);
    }
}
