using MOSMOS.Core.Text;

namespace MOSMOS.Tests.Core;

public sealed class FileReferenceTests
{
    [Fact]
    public void TryParse_RelativePathWithLineAndColumn()
    {
        Assert.True(FileReference.TryParse("src/MOSMOS.Desktop/MainWindow.xaml:42:7", out var reference, out var trailing));

        Assert.Equal("src/MOSMOS.Desktop/MainWindow.xaml", reference.Path);
        Assert.Equal(42, reference.Line);
        Assert.Equal(7, reference.Column);
        Assert.Equal("src/MOSMOS.Desktop/MainWindow.xaml:42:7", reference.DisplayTarget);
        Assert.Equal(string.Empty, trailing);
    }

    [Fact]
    public void TryParse_AbsoluteWindowsPathWithLine_DoesNotTreatDriveColonAsLine()
    {
        Assert.True(FileReference.TryParse(@"C:\Users\dev\project\Program.cs:120", out var reference, out var trailing));

        Assert.Equal(@"C:\Users\dev\project\Program.cs", reference.Path);
        Assert.Equal(120, reference.Line);
        Assert.Null(reference.Column);
        Assert.Equal(string.Empty, trailing);
    }

    [Fact]
    public void TryParse_AbsoluteWindowsPathWithoutLine_KeepsDriveColon()
    {
        Assert.True(FileReference.TryParse(@"C:\Users\dev\project\Program.cs", out var reference));

        Assert.Equal(@"C:\Users\dev\project\Program.cs", reference.Path);
        Assert.Null(reference.Line);
        Assert.Null(reference.Column);
    }

    [Fact]
    public void TryParse_BacktickedPathWithLine()
    {
        Assert.True(FileReference.TryParse("`docs/ARCHITECTURE.md:88`", out var reference, out var trailing));

        Assert.Equal("docs/ARCHITECTURE.md", reference.Path);
        Assert.Equal(88, reference.Line);
        Assert.Equal(string.Empty, trailing);
    }

    [Fact]
    public void TryParse_PeelsSentencePunctuationAndUnmatchedParentheses()
    {
        Assert.True(FileReference.TryParse("src/Foo.cs:12).", out var reference, out var trailing));

        Assert.Equal("src/Foo.cs", reference.Path);
        Assert.Equal(12, reference.Line);
        Assert.Equal(").", trailing);
    }

    [Fact]
    public void TryParse_KeepsBalancedParenthesesInFileName()
    {
        Assert.True(FileReference.TryParse("docs/Guide (v2).md", out var reference));

        Assert.Equal("docs/Guide (v2).md", reference.Path);
        Assert.Null(reference.Line);
    }

    [Fact]
    public void TryParse_RejectsBareDriveAndUrls()
    {
        Assert.False(FileReference.TryParse("C:", out _));
        Assert.False(FileReference.TryParse("https://example.com/file.cs", out _));
        Assert.False(FileReference.TryParse("   ", out _));
        Assert.False(FileReference.TryParse(null, out _));
    }

    [Theory]
    [InlineData("src/Foo.cs", true)]
    [InlineData("src/Foo.cs:12", true)]
    [InlineData(@"C:\work\app\README.md", true)]
    [InlineData("MainWindow.xaml", true)]
    [InlineData("Console.WriteLine()", false)]
    [InlineData("just some words", false)]
    [InlineData("https://example.com/a/b", false)]
    public void LooksLikePath_DistinguishesFileReferencesFromInlineCode(string token, bool expected)
    {
        var parsed = FileReference.TryParse(token, out var reference);
        var looksLikePath = parsed && FileReference.LooksLikePath(reference.Path);

        Assert.Equal(expected, looksLikePath);
    }

    [Theory]
    [InlineData("screenshots/ui.png", true)]
    [InlineData("screenshots/ui.JPG", true)]
    [InlineData("screenshots/ui.webp", true)]
    [InlineData("screenshots/ui.gif", true)]
    [InlineData("src/MainWindow.xaml", false)]
    [InlineData("screenshots/ui.bmp", false)]
    public void LooksLikeImage_RecognizesSupportedImageExtensions(string path, bool expected)
    {
        Assert.Equal(expected, FileReference.LooksLikeImage(path));
    }

    [Fact]
    public void DisplayName_MapsCanonicalLanguagesAndPathHints()
    {
        Assert.Equal("C#", SyntaxHighlighter.DisplayName(SyntaxHighlighter.NormalizeLanguage("cs")));
        Assert.Equal("XAML", SyntaxHighlighter.DisplayName(SyntaxHighlighter.LanguageFromPath("MainWindow.xaml"), "MainWindow.xaml"));
        Assert.Equal("MSBuild", SyntaxHighlighter.DisplayName(SyntaxHighlighter.LanguageFromPath("MOSMOS.csproj"), "MOSMOS.csproj"));
        Assert.Equal("JSON", SyntaxHighlighter.DisplayName("json"));
        Assert.Equal("JSONC", SyntaxHighlighter.DisplayName("jsonc", "settings.jsonc"));
        Assert.Equal("C++", SyntaxHighlighter.DisplayName(SyntaxHighlighter.LanguageFromPath("main.cpp"), "main.cpp"));
        Assert.Equal("Plain text", SyntaxHighlighter.DisplayName("unknown"));
        Assert.Equal("XAML", SyntaxHighlighter.DisplayName("xaml"));
    }
}
