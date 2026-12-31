using System.Globalization;
using System.IO;
using MOSMOS.Core.Agents;
using MOSMOS.Desktop.ViewModels;
using MOSMOS.Models;
using MOSMOS.Tools.Editing;

namespace MOSMOS.Desktop.Tests;

public sealed class MainViewModelHelperTests
{
    [Theory]
    [InlineData("", false, AgentTaskKind.General)]
    [InlineData("   ", false, AgentTaskKind.General)]
    [InlineData("hello world", false, AgentTaskKind.General)]
    [InlineData("Fix the failing build", false, AgentTaskKind.Coding)]
    [InlineData("fix the failing build", true, AgentTaskKind.Planning)]
    [InlineData("What is a monad?", false, AgentTaskKind.QuickLookup)]
    [InlineData("Explain how the agent loop works", false, AgentTaskKind.QuickLookup)]
    [InlineData("review this pull request", false, AgentTaskKind.Review)]
    [InlineData("review src/app.cs", false, AgentTaskKind.Review)]
    public void ClassifyTaskKind_UsesPlanModeShortLookupReviewAndCodingRules(
        string text,
        bool planMode,
        AgentTaskKind expected)
    {
        Assert.Equal(expected, MainViewModel.ClassifyTaskKind(text, planMode));
    }

    [Fact]
    public void ClassifyTaskKind_IgnoresLongLookupPhrasing()
    {
        var text = "what " + new string('x', 120);

        Assert.Equal(AgentTaskKind.General, MainViewModel.ClassifyTaskKind(text, planMode: false));
    }

    [Theory]
    [InlineData("openai", "gpt-4", "openai\0gpt-4")]
    [InlineData(" openai ", " gpt-4 ", "openai\0gpt-4")]
    public void ModelIdentity_TrimsProviderAndModel(string providerId, string modelId, string expected)
    {
        Assert.Equal(expected, MainViewModel.ModelIdentity(providerId, modelId));
    }

    [Theory]
    [InlineData(0, 0, "0 attachments")]
    [InlineData(1, 0, "1 file(s)")]
    [InlineData(0, 2, "2 image(s)")]
    [InlineData(2, 3, "2 file(s) and 3 image(s)")]
    public void FormatIncludedCount_DescribesAttachments(int files, int images, string expected)
    {
        Assert.Equal(expected, MainViewModel.FormatIncludedCount(files, images));
    }

    [Fact]
    public void ClipMentionText_LeavesShortTextAndClipsLongText()
    {
        Assert.Equal("short", MainViewModel.ClipMentionText("short", 10));

        var clipped = MainViewModel.ClipMentionText("abcdefghij", 5);

        Assert.StartsWith("abcde", clipped, StringComparison.Ordinal);
        Assert.True(clipped.Length > 5);
    }

    [Theory]
    [InlineData("a&b", "a&amp;b")]
    [InlineData("say \"hi\"", "say &quot;hi&quot;")]
    [InlineData("<tag>", "&lt;tag&gt;")]
    public void EscapeAttribute_EscapesXmlSensitiveCharacters(string input, string expected)
    {
        Assert.Equal(expected, MainViewModel.EscapeAttribute(input));
    }

    [Fact]
    public void BuildPromptWithIncludedFiles_WithoutFiles_ReturnsTextUnchanged()
    {
        Assert.Equal("plain prompt", MainViewModel.BuildPromptWithIncludedFiles("plain prompt", []));
    }

    [Fact]
    public void BuildPromptWithIncludedFiles_AppendsEscapedWorkspaceFileAndContent()
    {
        var file = WorkspaceFile("src/a&b.cs", "int x;");

        var prompt = MainViewModel.BuildPromptWithIncludedFiles("Check this", [file]);

        Assert.Contains("Check this", prompt, StringComparison.Ordinal);
        Assert.Contains("<included_file path=\"src/a&amp;b.cs\">", prompt, StringComparison.Ordinal);
        Assert.Contains("int x;", prompt, StringComparison.Ordinal);
        Assert.Contains("</included_file>", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("outside_workspace", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPromptWithIncludedFiles_ExternalFile_MarksReadOnlyAndAddsWarning()
    {
        var file = ExternalFile(@"C:\external\notes.txt", "secret notes");

        var prompt = MainViewModel.BuildPromptWithIncludedFiles("Read", [file]);

        Assert.Contains("path=\"C:\\external\\notes.txt\" outside_workspace=\"true\"", prompt, StringComparison.Ordinal);
        Assert.Contains("secret notes", prompt, StringComparison.Ordinal);
        Assert.Contains("outside the active project folder", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unsupported_image_type", false, "not a supported image")]
    [InlineData("file_too_large", false, "MB image limit")]
    [InlineData("access_denied", true, "access was denied")]
    [InlineData("access_denied", false, "outside the active project folder")]
    public void DescribeIncludedImageFailure_MapsErrorCodes(string code, bool external, string expectedFragment)
    {
        var load = new WorkspaceImageLoadResult { Success = false, ErrorCode = code, IsExternal = external };

        var message = MainViewModel.DescribeIncludedImageFailure(load, "photo.png");

        Assert.Contains(expectedFragment, message, StringComparison.Ordinal);
        Assert.Contains("photo.png", message, StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeIncludedImageFailure_UnknownCode_UsesProviderMessageOrFallback()
    {
        var withMessage = new WorkspaceImageLoadResult { Success = false, ErrorCode = "other", ErrorMessage = "custom reason" };
        var withoutMessage = new WorkspaceImageLoadResult { Success = false, ErrorCode = "other" };

        Assert.Equal("custom reason", MainViewModel.DescribeIncludedImageFailure(withMessage, "a.png"));
        Assert.Equal("'a.png' could not be included.", MainViewModel.DescribeIncludedImageFailure(withoutMessage, "a.png"));
    }

    [Theory]
    [InlineData("binary_file", "binary file")]
    [InlineData("file_too_large", "text limit")]
    [InlineData("is_directory", "is a folder")]
    [InlineData("unsupported_encoding", "UTF-8 or UTF-16")]
    [InlineData("access_denied", "outside the active project folder")]
    public void DescribeIncludedFileFailure_MapsErrorCodes(string code, string expectedFragment)
    {
        var load = new EditorFileLoadResult { Success = false, ErrorCode = code };

        var message = MainViewModel.DescribeIncludedFileFailure(load, "notes.txt");

        Assert.Contains(expectedFragment, message, StringComparison.Ordinal);
        Assert.Contains("notes.txt", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("  plain  ", "plain")]
    [InlineData("\"quoted path\"", "quoted path")]
    [InlineData("'single'", "single")]
    [InlineData("\"  spaced  \"", "spaced")]
    [InlineData("\"mismatched'", "\"mismatched'")]
    public void UnquoteSlashArgument_TrimsAndRemovesMatchingQuotes(string argument, string expected)
    {
        Assert.Equal(expected, MainViewModel.UnquoteSlashArgument(argument));
    }

    [Theory]
    [InlineData("", null, null)]
    [InlineData("src\\a.cs", "src/a.cs", null)]
    [InlineData("src\\a.cs:42", "src/a.cs", 42)]
    [InlineData("\"dir\\b.cs:7\"", "dir/b.cs", 7)]
    [InlineData("src\\a.cs:0", "src/a.cs:0", null)]
    [InlineData("a:b", "a:b", null)]
    public void ParseEditorTarget_SplitsPathAndPositiveLineNumber(string argument, string? path, int? line)
    {
        var request = MainViewModel.ParseEditorTarget(argument);

        Assert.Equal(path, request.RelativePath);
        Assert.Equal(line, request.Line);
    }

    [Fact]
    public void NormalizeExistingDirectory_AcceptsOnlyExistingFullyQualifiedDirectories()
    {
        var existing = Path.TrimEndingDirectorySeparator(Path.GetTempPath());

        Assert.Null(MainViewModel.NormalizeExistingDirectory(null));
        Assert.Null(MainViewModel.NormalizeExistingDirectory("   "));
        Assert.Null(MainViewModel.NormalizeExistingDirectory("relative\\folder"));
        Assert.Equal(existing, MainViewModel.NormalizeExistingDirectory(Path.GetTempPath()));
        Assert.Null(MainViewModel.NormalizeExistingDirectory(
            Path.Combine(Path.GetTempPath(), "MOSMOS-missing-" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void BuildAssistantFooter_IncludesModelElapsedAndTokens_ButHidesNormalFinishReasons()
    {
        var model = new ModelDescriptor("p", "Provider", "gpt-x", "GPT X");

        var footer = MainViewModel.BuildAssistantFooter(model, TimeSpan.FromSeconds(2), "stop", 12);

        Assert.Contains("gpt-x", footer, StringComparison.Ordinal);
        Assert.Contains(2.0.ToString("0.0", CultureInfo.CurrentCulture) + "s", footer, StringComparison.Ordinal);
        Assert.Contains("12 tokens", footer, StringComparison.Ordinal);
        Assert.DoesNotContain("stop", footer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildAssistantFooter_ShowsNonStandardFinishReason_AndOmitsMissingTokens()
    {
        var model = new ModelDescriptor("p", "Provider", "gpt-x", "GPT X");

        var withReason = MainViewModel.BuildAssistantFooter(model, TimeSpan.FromSeconds(1), "length", null);
        var minimal = MainViewModel.BuildAssistantFooter(model, TimeSpan.FromSeconds(1), null, null);

        Assert.Contains("length", withReason, StringComparison.Ordinal);
        Assert.DoesNotContain("tokens", withReason, StringComparison.Ordinal);
        Assert.Contains("gpt-x", minimal, StringComparison.Ordinal);
        Assert.DoesNotContain("tokens", minimal, StringComparison.Ordinal);
    }

    [Fact]
    public void SummarizeWork_ReturnsNullForNoInvocations()
    {
        Assert.Null(MainViewModel.SummarizeWork([]));
    }

    [Fact]
    public void SummarizeWork_ListsSuccessfulAndFailedCalls_WithSanitizedTarget()
    {
        var invocations = new List<ToolInvocationRecord>
        {
            Invocation("read_file", "{\"path\":\"src/a.cs\"}", success: true),
            Invocation("edit_file", "{\"filePath\":\"line1\\nline2\"}", success: false),
            Invocation("build_project", "not json", success: false),
        };

        var summary = MainViewModel.SummarizeWork(invocations);

        Assert.NotNull(summary);
        var lines = summary.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal("- read_file src/a.cs (completed)", lines[0]);
        Assert.Equal("- edit_file line1 line2 (failed)", lines[1]);
        Assert.Equal("- build_project (failed)", lines[2]);
    }

    [Fact]
    public void SummarizeWork_TruncatesOlderCallsAndLongTargets()
    {
        var invocations = Enumerable.Range(0, 26)
            .Select(index => Invocation(
                "read_file",
                index == 25 ? "{\"path\":\"" + new string('x', 220) + "\"}" : "{}",
                success: true))
            .ToList();

        var summary = MainViewModel.SummarizeWork(invocations);

        Assert.NotNull(summary);
        var lines = summary.Split('\n');
        Assert.Equal(25, lines.Length);
        Assert.Equal("Earlier tool calls omitted (2).", lines[0]);
        Assert.StartsWith("- read_file ", lines[24], StringComparison.Ordinal);
        Assert.EndsWith(" (completed)", lines[24], StringComparison.Ordinal);
        Assert.True(lines[24].Length <= "- read_file ".Length + 200 + 1 + " (completed)".Length);
    }

    private static IncludedFileViewModel WorkspaceFile(string relativePath, string content) =>
        new(new EditorFileLoadResult
        {
            Success = true,
            RelativePath = relativePath,
            FullPath = "C:\\ws\\" + relativePath.Replace('/', '\\'),
            Content = content,
        });

    private static IncludedFileViewModel ExternalFile(string fullPath, string content) =>
        new(new EditorFileLoadResult
        {
            Success = true,
            RelativePath = Path.GetFileName(fullPath),
            FullPath = fullPath,
            Content = content,
            IsExternal = true,
        });

    private static ToolInvocationRecord Invocation(string toolName, string argumentsJson, bool success) =>
        new()
        {
            ToolCallId = Guid.NewGuid().ToString("N"),
            ToolName = toolName,
            ArgumentsJson = argumentsJson,
            Result = new ToolResult { Success = success },
        };
}
