using MOSMOS.Core.Commands;

namespace MOSMOS.Tests.Core;

public sealed class SlashCommandTests
{
    [Fact]
    public void Parse_RecognizesCommandNameAndArgument()
    {
        var result = SlashCommandParser.Parse("  /search hello world  ");

        Assert.True(result.IsSlashCommand);
        Assert.True(result.IsKnown);
        Assert.Equal("search", result.Name);
        Assert.Equal("hello world", result.Argument);
        Assert.NotNull(result.Command);
        Assert.True(result.Command!.RequiresArgument);
        Assert.Equal("/search <query>", result.Command.Usage);
    }

    [Fact]
    public void Parse_IsCaseInsensitiveAndResolvesAliases()
    {
        var upper = SlashCommandParser.Parse("/SEARCH needle");
        var alias = SlashCommandParser.Parse("/full");
        var memoryAlias = SlashCommandParser.Parse("/context");

        Assert.True(upper.IsKnown);
        Assert.Equal("search", upper.Command!.Name);
        Assert.Equal("needle", upper.Argument);
        Assert.True(alias.IsKnown);
        Assert.Equal("access", alias.Command!.Name);
        Assert.Equal(string.Empty, alias.Argument);
        Assert.True(memoryAlias.IsKnown);
        Assert.Equal("memory", memoryAlias.Command!.Name);
    }

    [Theory]
    [InlineData("hello /search x")]
    [InlineData("/")]
    [InlineData("/ search")]
    [InlineData("plain text")]
    [InlineData("")]
    public void Parse_DoesNotTreatNonLeadingOrBareSlashAsCommand(string input)
    {
        var result = SlashCommandParser.Parse(input);

        Assert.False(result.IsSlashCommand);
        Assert.False(result.IsKnown);
        Assert.Null(result.Command);
    }

    [Fact]
    public void Parse_UnknownCommandIsFlaggedButStillSlashCommand()
    {
        var result = SlashCommandParser.Parse("/frobnicate value");

        Assert.True(result.IsSlashCommand);
        Assert.False(result.IsKnown);
        Assert.Null(result.Command);
        Assert.Equal("frobnicate", result.Name);
        Assert.Equal("value", result.Argument);
    }

    [Fact]
    public void Suggest_FiltersCatalogByPrefixAndStopsOnceArgumentsBegin()
    {
        var slash = SlashCommandCatalog.Suggest("/");
        var se = SlashCommandCatalog.Suggest("/se");
        var plan = SlashCommandCatalog.Suggest("/pl");
        var memory = SlashCommandCatalog.Suggest("/mem");
        var typed = SlashCommandCatalog.Suggest("/search hello");
        var text = SlashCommandCatalog.Suggest("search");

        Assert.Equal(8, slash.Count);
        Assert.All(se, definition => Assert.StartsWith("se", definition.Name, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(se, definition => definition.Name == "search");
        Assert.Contains(se, definition => definition.Name == "settings");
        Assert.Equal("plan", Assert.Single(plan).Name);
        Assert.Equal("memory", Assert.Single(memory).Name);
        Assert.Empty(typed);
        Assert.Empty(text);
    }

    [Fact]
    public void Parse_BuildAndPlanCommandsSelectAgentModes()
    {
        var build = SlashCommandParser.Parse("/build");
        var plan = SlashCommandParser.Parse("/plan");

        Assert.True(build.IsKnown);
        Assert.Equal("build", build.Name);
        Assert.Equal("/build", build.Command!.Usage);
        Assert.True(plan.IsKnown);
        Assert.Equal("plan", plan.Name);
        Assert.Contains(SlashCommandCatalog.Suggest("/bu"), definition => definition.Name == "build");
        Assert.Contains(SlashCommandCatalog.Suggest("/pl"), definition => definition.Name == "plan");
    }

    [Fact]
    public void Parse_CompactCommandAcceptsOptionalFocusArgument()
    {
        var withFocus = SlashCommandParser.Parse("/compact focus on the tests");
        var withoutFocus = SlashCommandParser.Parse("/compact");

        Assert.True(withFocus.IsKnown);
        Assert.Equal("compact", withFocus.Name);
        Assert.Equal("focus on the tests", withFocus.Argument);
        Assert.True(withFocus.Command!.AcceptsArgument);
        Assert.False(withFocus.Command.RequiresArgument);
        Assert.Equal("/compact [focus]", withFocus.Command.Usage);
        Assert.True(withoutFocus.IsKnown);
        Assert.Equal(string.Empty, withoutFocus.Argument);
        Assert.Contains(SlashCommandCatalog.Suggest("/co"), definition => definition.Name == "compact");
    }

    [Fact]
    public void FormatHelp_ListsEveryCommandUsage()
    {
        var help = SlashCommandCatalog.FormatHelp();

        foreach (var definition in SlashCommandCatalog.All)
        {
            Assert.Contains(definition.Usage, help);
            Assert.Contains(definition.Description, help);
        }
    }
}
