using System.Windows.Media;
using MOSMOS.Desktop.Services;
using MOSMOS.Models;

namespace MOSMOS.Desktop.Tests;

public sealed class ThemeServiceTests
{
    [Fact]
    public void Themes_CoverAllKnownThemeIds_InOrder()
    {
        var service = new ThemeService();

        Assert.Equal(AppSettingsDefaults.ThemeIds, service.Themes.Select(theme => theme.Id).ToArray());
        Assert.All(service.Themes, theme =>
        {
            Assert.False(string.IsNullOrWhiteSpace(theme.Name));
            Assert.False(string.IsNullOrWhiteSpace(theme.Description));
            Assert.Contains(theme.ModeLabel, new[] { "LIGHT", "DARK" });
        });
    }

    [Theory]
    [InlineData("paper", true)]
    [InlineData("solarized-light", true)]
    [InlineData("gruvbox-light", true)]
    [InlineData("nord-light", true)]
    [InlineData("tokyo", false)]
    [InlineData("catppuccin", false)]
    [InlineData("dracula", false)]
    [InlineData("gruvbox", false)]
    [InlineData("nord", false)]
    [InlineData("rosepine", false)]
    [InlineData("solarized", false)]
    [InlineData("amber", false)]
    [InlineData("cyan", false)]
    public void Themes_LightModeLabelMatchesGroundBrightness(string id, bool isLight)
    {
        var theme = Assert.Single(new ThemeService().Themes, option => option.Id == id);

        Assert.Equal(isLight ? "LIGHT" : "DARK", theme.ModeLabel);
        var ground = ((SolidColorBrush)theme.PreviewGround).Color;
        double luminance = (0.2126 * ground.R + 0.7152 * ground.G + 0.0722 * ground.B) / 255.0;
        Assert.Equal(isLight, luminance > 0.5);
    }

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
