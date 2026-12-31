using MOSMOS.Core.Text;

namespace MOSMOS.Tests.Core;

public sealed class CodeFenceTests
{
    [Fact]
    public void Split_WithoutFence_ReturnsOriginalProseUnchanged()
    {
        const string content = "Plain **bold** text\r\nsecond line with `code`";

        var segments = CodeFence.Split(content);

        var segment = Assert.Single(segments);
        Assert.False(segment.IsCode);
        Assert.Equal(content, segment.Text);
    }

    [Fact]
    public void Split_FencedBlockWithLanguage_ReturnsProseCodeProse()
    {
        const string content = "Intro line\n```csharp\nvar x = 1;\n```\nOutro line";

        var segments = CodeFence.Split(content);

        Assert.Collection(
            segments,
            segment =>
            {
                Assert.False(segment.IsCode);
                Assert.Equal("Intro line", segment.Text);
            },
            segment =>
            {
                Assert.True(segment.IsCode);
                Assert.Equal("csharp", segment.Language);
                Assert.Equal("var x = 1;", segment.Text);
            },
            segment =>
            {
                Assert.False(segment.IsCode);
                Assert.Equal("Outro line", segment.Text);
            });
    }

    [Fact]
    public void Split_BlankLinesAroundFence_AreNotRepeatedAsEmptyProse()
    {
        const string content = "Before\n\n```ts title=Demo\nlet a = 1;\nlet b = 2;\n```\n\nAfter\n";

        var segments = CodeFence.Split(content);

        Assert.Collection(
            segments,
            segment =>
            {
                Assert.False(segment.IsCode);
                Assert.Equal("Before", segment.Text);
            },
            segment =>
            {
                Assert.True(segment.IsCode);
                Assert.Equal("typescript", segment.Language);
                Assert.Equal("let a = 1;\nlet b = 2;", segment.Text);
            },
            segment =>
            {
                Assert.False(segment.IsCode);
                Assert.Equal("After", segment.Text);
            });
    }

    [Fact]
    public void Split_UnclosedFence_RunsToEndOfMessage()
    {
        const string content = "Lead\n~~~python\nprint(1)\nprint(2)";

        var segments = CodeFence.Split(content);

        Assert.Collection(
            segments,
            segment => Assert.Equal("Lead", segment.Text),
            segment =>
            {
                Assert.True(segment.IsCode);
                Assert.Equal("python", segment.Language);
                Assert.Equal("print(1)\nprint(2)", segment.Text);
            });
    }

    [Fact]
    public void Split_ClosingFenceWithTrailingText_DoesNotCloseBlock()
    {
        const string content = "```js\nlet a = 1;\n``` trailing\n```";

        var segments = CodeFence.Split(content);

        var code = Assert.Single(segments);
        Assert.True(code.IsCode);
        Assert.Equal("javascript", code.Language);
        Assert.Equal("let a = 1;\n``` trailing", code.Text);
    }

    [Fact]
    public void Split_FourSpaceIndentedBackticks_AreNotAFence()
    {
        const string content = "    ```not a fence\nstill prose";

        var segment = Assert.Single(CodeFence.Split(content));
        Assert.False(segment.IsCode);
        Assert.Equal(content, segment.Text);
    }

    [Fact]
    public void Split_EmptyOrNull_ReturnsNoSegments()
    {
        Assert.Empty(CodeFence.Split(string.Empty));
        Assert.Empty(CodeFence.Split(null));
    }
}
