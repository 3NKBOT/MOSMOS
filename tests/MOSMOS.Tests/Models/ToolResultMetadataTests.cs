using MOSMOS.Models;
using Xunit;

namespace MOSMOS.Tests.Models;

public sealed class ToolResultMetadataTests
{
    [Fact]
    public void Ok_PreservesNonEmptyMetadata()
    {
        var metadata = new Dictionary<string, string> { ["lines"] = "42", ["encoding"] = "utf-8" };
        var result = ToolResult.Ok("file content", metadata: metadata);

        Assert.True(result.Success);
        Assert.NotNull(result.Metadata);
        Assert.Equal("42", result.Metadata["lines"]);
        Assert.Equal("utf-8", result.Metadata["encoding"]);
    }

    [Fact]
    public void Fail_PreservesNonEmptyMetadata_AndOmitsEmpty()
    {
        var withMeta = ToolResult.Fail("exit_nonzero", "Command failed", metadata: new Dictionary<string, string> { ["exit_code"] = "1" });
        var emptyMeta = ToolResult.Fail("exit_nonzero", "Command failed", metadata: new Dictionary<string, string>());

        Assert.False(withMeta.Success);
        Assert.Equal("1", withMeta.Metadata?["exit_code"]);
        Assert.Null(emptyMeta.Metadata);
    }
}
