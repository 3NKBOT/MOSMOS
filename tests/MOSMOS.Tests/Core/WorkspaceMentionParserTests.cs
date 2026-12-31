using MOSMOS.Core.Agents;

namespace MOSMOS.Tests.Core;

public sealed class WorkspaceMentionParserTests
{
    [Fact]
    public void Parse_ExtractsFilesAndSymbolsAndIgnoresEmailsEscapesAndDuplicates()
    {
        var mentions = WorkspaceMentionParser.Parse(
            "Check @src/App.cs, @\"docs/User Guide.md\", @AgentTask and @Type.Member (also @src/App.cs). " +
            "Email dev@example.com and \\@NotMention stay plain.");

        Assert.Equal(["src/App.cs", "docs/User Guide.md"], mentions.FilePaths);
        Assert.Equal(["AgentTask", "Type.Member"], mentions.Symbols);
        Assert.Equal(0, mentions.Omitted);
    }

    [Fact]
    public void Parse_CapsMentionsAndReportsOmittedCount()
    {
        var text = string.Join(' ', Enumerable.Range(0, WorkspaceMentionParser.MaxMentions + 3).Select(i => $"@Symbol{i}"));

        var mentions = WorkspaceMentionParser.Parse(text);

        Assert.Equal(WorkspaceMentionParser.MaxMentions, mentions.Symbols.Count);
        Assert.Empty(mentions.FilePaths);
        Assert.Equal(3, mentions.Omitted);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no mentions here")]
    [InlineData("@ @123 @foo-bar")]
    [InlineData("foo@bar.com")]
    [InlineData("\\@Escaped")]
    public void Parse_ReturnsEmptyForInvalidOrAbsentMentions(string text)
    {
        var mentions = WorkspaceMentionParser.Parse(text);

        Assert.Empty(mentions.FilePaths);
        Assert.Empty(mentions.Symbols);
        Assert.Equal(0, mentions.Omitted);
    }
}
