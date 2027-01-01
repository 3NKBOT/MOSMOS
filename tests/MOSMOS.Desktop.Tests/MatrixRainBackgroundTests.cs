using MOSMOS.Desktop;

namespace MOSMOS.Desktop.Tests;

public sealed class MatrixRainBackgroundTests
{
    [Theory]
    [InlineData("hacker", true, false, MatrixRainRenderMode.Animated)]
    [InlineData("hacker", true, true, MatrixRainRenderMode.Static)]
    [InlineData("HACKER", true, false, MatrixRainRenderMode.Animated)]
    [InlineData("hacker", false, false, MatrixRainRenderMode.Hidden)]
    [InlineData("hacker", false, true, MatrixRainRenderMode.Hidden)]
    [InlineData("forge", true, false, MatrixRainRenderMode.Hidden)]
    [InlineData("tokyo", true, true, MatrixRainRenderMode.Hidden)]
    [InlineData(null, true, false, MatrixRainRenderMode.Hidden)]
    [InlineData("", true, false, MatrixRainRenderMode.Hidden)]
    public void ResolveRenderMode_GatesAnimationOnHackerThemePatternAndMotion(
        string? themeId,
        bool patternEnabled,
        bool reducedMotion,
        MatrixRainRenderMode expected)
    {
        Assert.Equal(expected, MatrixRainBackground.ResolveRenderMode(themeId, patternEnabled, reducedMotion));
    }

    [Fact]
    public void Hash_IsDeterministicForColumnRowAndSeed()
    {
        var first = MatrixRainBackground.Hash(5, 12, 3);
        var second = MatrixRainBackground.Hash(5, 12, 3);
        var differentRow = MatrixRainBackground.Hash(5, 13, 3);
        var differentColumn = MatrixRainBackground.Hash(6, 12, 3);

        Assert.Equal(first, second);
        Assert.NotEqual(first, differentRow);
        Assert.NotEqual(first, differentColumn);
    }
}
