using MOSMOS.Core.Text;

namespace MOSMOS.Tests.Core;

public sealed class SyntaxHighlighterTests
{
    [Theory]
    [InlineData("Program.cs", "csharp")]
    [InlineData("MainWindow.xaml", "xml")]
    [InlineData("appsettings.json", "json")]
    [InlineData("README.md", "markdown")]
    [InlineData("scripts/publish.ps1", "powershell")]
    [InlineData("notes.unknown", "plaintext")]
    [InlineData("", "plaintext")]
    public void LanguageFromPath_MapsCommonExtensions(string path, string expected)
    {
        Assert.Equal(expected, SyntaxHighlighter.LanguageFromPath(path));
    }

    [Theory]
    [InlineData("CS", "csharp")]
    [InlineData("c#", "csharp")]
    [InlineData("language-ts", "typescript")]
    [InlineData("xaml", "xml")]
    [InlineData("csharp title=Demo", "csharp")]
    [InlineData("", "plaintext")]
    [InlineData("brainfuck", "plaintext")]
    public void NormalizeLanguage_ResolvesAliasesAndUnknownLanguages(string language, string expected)
    {
        Assert.Equal(expected, SyntaxHighlighter.NormalizeLanguage(language));
    }

    [Fact]
    public void Tokenize_CSharp_ColoursKeywordsStringsCommentsNumbersTypesAndCalls()
    {
        const string source = "public class Demo\n{\n    // note\n    private readonly string _name = \"MOSMOS\";\n    public int Count(int value) => value + 42;\n}";

        var tokens = SyntaxHighlighter.Tokenize(source, "csharp");

        Assert.Equal(source, Flatten(tokens));
        Assert.Equal(CodeTokenKind.Keyword, KindOf(tokens, "public"));
        Assert.Equal(CodeTokenKind.Keyword, KindOf(tokens, "string"));
        Assert.Equal(CodeTokenKind.Type, KindOf(tokens, "Demo"));
        Assert.Equal(CodeTokenKind.Comment, KindOf(tokens, "// note"));
        Assert.Equal(CodeTokenKind.String, KindOf(tokens, "\"MOSMOS\""));
        Assert.Equal(CodeTokenKind.Number, KindOf(tokens, "42"));
        Assert.Equal(CodeTokenKind.Function, KindOf(tokens, "Count"));
    }

    [Fact]
    public void Tokenize_Xaml_ColoursTagsAttributesStringsAndComments()
    {
        const string source = "<Button Content=\"Save\" Click=\"OnSave\">\n  <!-- note -->\n  <TextBlock Text=\"Hi\" />\n</Button>";

        var tokens = SyntaxHighlighter.Tokenize(source, "xaml");

        Assert.Equal(source, Flatten(tokens));
        Assert.Equal(CodeTokenKind.Tag, KindOf(tokens, "<Button"));
        Assert.Equal(CodeTokenKind.Attribute, KindOf(tokens, "Content"));
        Assert.Equal(CodeTokenKind.String, KindOf(tokens, "\"Save\""));
        Assert.Equal(CodeTokenKind.Comment, KindOf(tokens, "<!-- note -->"));
        Assert.Equal(CodeTokenKind.Tag, KindOf(tokens, "/>"));
    }

    [Fact]
    public void Tokenize_Json_ColoursPropertyNamesStringsNumbersAndLiterals()
    {
        const string source = "{\n  \"name\": \"MOSMOS\",\n  \"count\": 3,\n  \"ok\": true\n}";

        var tokens = SyntaxHighlighter.Tokenize(source, "json");

        Assert.Equal(source, Flatten(tokens));
        Assert.Equal(CodeTokenKind.Property, KindOf(tokens, "\"name\""));
        Assert.Equal(CodeTokenKind.String, KindOf(tokens, "\"MOSMOS\""));
        Assert.Equal(CodeTokenKind.Number, KindOf(tokens, "3"));
        Assert.Equal(CodeTokenKind.Keyword, KindOf(tokens, "true"));
    }

    [Fact]
    public void Tokenize_Python_ColoursTripleQuotedStringsFunctionsAndKeywords()
    {
        const string source = "def greet(name):\n    \"\"\"Return a greeting.\"\"\"\n    # note\n    return f\"Hello {name}\"";

        var tokens = SyntaxHighlighter.Tokenize(source, "py");

        Assert.Equal(source, Flatten(tokens));
        Assert.Equal(CodeTokenKind.Keyword, KindOf(tokens, "def"));
        Assert.Equal(CodeTokenKind.Function, KindOf(tokens, "greet"));
        Assert.Equal(CodeTokenKind.String, KindOf(tokens, "\"\"\"Return a greeting.\"\"\""));
        Assert.Equal(CodeTokenKind.Comment, KindOf(tokens, "# note"));
        Assert.Equal(CodeTokenKind.String, KindOf(tokens, "f\"Hello {name}\""));
    }

    [Fact]
    public void Tokenize_Diff_ColoursAddedRemovedAndHeaderLines()
    {
        const string source = "--- a/Program.cs\n+++ b/Program.cs\n@@ -1 +1 @@\n-old\n+new\n context";

        var tokens = SyntaxHighlighter.Tokenize(source, "diff");

        Assert.Equal(source, Flatten(tokens));
        Assert.Equal(CodeTokenKind.DiffHeader, KindOf(tokens, "--- a/Program.cs"));
        Assert.Equal(CodeTokenKind.DiffHeader, KindOf(tokens, "+++ b/Program.cs"));
        Assert.Equal(CodeTokenKind.DiffHeader, KindOf(tokens, "@@ -1 +1 @@"));
        Assert.Equal(CodeTokenKind.DiffRemoved, KindOf(tokens, "-old"));
        Assert.Equal(CodeTokenKind.DiffAdded, KindOf(tokens, "+new"));
        Assert.Equal(CodeTokenKind.Plain, KindOf(tokens, " context"));
    }

    [Fact]
    public void TokenizeToolOutput_ReadFile_DimsHeaderAndGuttersAndHighlightsSource()
    {
        const string output = "File: src/App.cs (2 line(s), 42 bytes)\n  1| using System;\n  2| public class App { }";

        var tokens = SyntaxHighlighter.TokenizeToolOutput(output, "csharp", readFileOutput: true);

        Assert.Equal(output, Flatten(tokens));
        Assert.Equal(CodeTokenKind.Header, tokens[0].Kind);
        Assert.Equal("File: src/App.cs (2 line(s), 42 bytes)", tokens[0].Text);
        Assert.Contains(tokens, token => token.Kind == CodeTokenKind.Gutter && token.Text == "  1| ");
        Assert.Contains(tokens, token => token.Kind == CodeTokenKind.Keyword && token.Text == "using");
        Assert.Contains(tokens, token => token.Kind == CodeTokenKind.Type && token.Text == "System");
        Assert.Contains(tokens, token => token.Kind == CodeTokenKind.Type && token.Text == "App");
    }

    [Fact]
    public void Tokenize_Plaintext_KeepsTextInOnePlainToken()
    {
        const string text = "just some text";

        var tokens = SyntaxHighlighter.Tokenize(text, "txt");

        var token = Assert.Single(tokens);
        Assert.Equal(CodeTokenKind.Plain, token.Kind);
        Assert.Equal(text, token.Text);
    }

    private static string Flatten(IReadOnlyList<CodeToken> tokens) => string.Concat(tokens.Select(token => token.Text));

    private static CodeTokenKind KindOf(IReadOnlyList<CodeToken> tokens, string text) =>
        tokens.First(token => string.Equals(token.Text, text, StringComparison.Ordinal)).Kind;
}
