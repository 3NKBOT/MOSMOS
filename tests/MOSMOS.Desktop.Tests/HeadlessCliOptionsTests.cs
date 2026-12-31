using MOSMOS.Desktop.Services;
using Xunit;

namespace MOSMOS.Desktop.Tests;

public sealed class HeadlessCliOptionsTests
{
    [Fact]
    public void TryParse_ReturnsFalseWhenNoExecFlag()
    {
        var ok = HeadlessCliOptions.TryParse(["--workspace", "C:\\repo"], out var options);

        Assert.False(ok);
        Assert.Null(options);
    }

    [Fact]
    public void TryParse_ParsesExecAndWorkspaceFlags()
    {
        var ok = HeadlessCliOptions.TryParse(
            ["--exec", "Summarize README", "--workspace", "C:\\repo"],
            out var options);

        Assert.True(ok);
        Assert.NotNull(options);
        Assert.Equal("Summarize README", options.Prompt);
        Assert.Equal("C:\\repo", options.WorkspacePath);
    }

    [Fact]
    public void TryParse_ParsesEqualsSyntax()
    {
        var ok = HeadlessCliOptions.TryParse(
            ["--exec=Run tests", "--workspace=D:\\src"],
            out var options);

        Assert.True(ok);
        Assert.NotNull(options);
        Assert.Equal("Run tests", options.Prompt);
        Assert.Equal("D:\\src", options.WorkspacePath);
    }
}
