using MOSMOS.Core.Agents;

namespace MOSMOS.Tests.Core;

public sealed class FileCreationIntentDetectorTests
{
    [Fact]
    public void Detect_ToolMentionWithPath_ReturnsToolAndPath()
    {
        var intent = FileCreationIntentDetector.Detect(
            "The user wants a landing page. I'll use create_file to write index.html with a hero section.");

        Assert.NotNull(intent);
        Assert.Equal("create_file", intent!.ToolName);
        Assert.Equal("index.html", intent.Path);
    }

    [Fact]
    public void Detect_WriteToolMention_ReturnsWriteFile()
    {
        var intent = FileCreationIntentDetector.Detect(
            "I should call write_file on src/app.js to replace the placeholder.");

        Assert.NotNull(intent);
        Assert.Equal("write_file", intent!.ToolName);
        Assert.Equal("src/app.js", intent.Path);
    }

    [Fact]
    public void Detect_ToolMentionWithoutPath_ReturnsEmptyPath()
    {
        var intent = FileCreationIntentDetector.Detect("Now I will invoke the create_file tool.");

        Assert.NotNull(intent);
        Assert.Equal("create_file", intent!.ToolName);
        Assert.Equal(string.Empty, intent.Path);
    }

    [Fact]
    public void Detect_IntentPhraseSplitAcrossReasoningDeltas_UsesAccumulatedText()
    {
        var accumulated = "Let me think. I need to create the landing page in " + "src/index.html " + "with a hero section.";

        var intent = FileCreationIntentDetector.Detect(accumulated);

        Assert.NotNull(intent);
        Assert.Equal("src/index.html", intent!.Path);
    }

    [Fact]
    public void Detect_WriteIntentPhrase_UsesWriteFile()
    {
        var intent = FileCreationIntentDetector.Detect("I will write README.md next.");

        Assert.NotNull(intent);
        Assert.Equal("write_file", intent!.ToolName);
        Assert.Equal("README.md", intent.Path);
    }

    [Fact]
    public void Detect_FilePathWithDirectoriesAndWindowsSeparators_IsExtracted()
    {
        var intent = FileCreationIntentDetector.Detect(
            "Use create_file to create the page at C:\\Users\\demo\\site\\about.html when ready.");

        Assert.NotNull(intent);
        Assert.Equal("C:\\Users\\demo\\site\\about.html", intent!.Path);
    }

    [Fact]
    public void Detect_SectionEditPlanWithoutFileName_ReturnsFileChangeIntent()
    {
        const string reasoning =
            "I need to add proper About and Contact/Support sections to the website. " +
            "I need to: 1. Create a proper About Us section with more content. " +
            "Let me add these missing sections before the features section and improve the footer structure.";

        var intent = FileCreationIntentDetector.Detect(reasoning);

        Assert.NotNull(intent);
        Assert.Equal("write_file", intent!.ToolName);
        Assert.Equal(string.Empty, intent.Path);
    }

    [Fact]
    public void Detect_EditPlanWithFileInSameSentence_ExtractsPath()
    {
        var intent = FileCreationIntentDetector.Detect("Let me update the footer structure in index.html.");

        Assert.NotNull(intent);
        Assert.Equal("write_file", intent!.ToolName);
        Assert.Equal("index.html", intent.Path);
    }

    [Theory]
    [InlineData("Let me read README.md first.")]
    [InlineData("I created index.html earlier, now I should verify it.")]
    [InlineData("The existing app.js already handles the click event.")]
    [InlineData("I added the sections to index.html and verified the footer.")]
    [InlineData("I will verify the page after inspecting the styles.")]
    [InlineData("")]
    public void Detect_NoFileCreationIntent_ReturnsNull(string reasoning)
    {
        Assert.Null(FileCreationIntentDetector.Detect(reasoning));
    }
}
