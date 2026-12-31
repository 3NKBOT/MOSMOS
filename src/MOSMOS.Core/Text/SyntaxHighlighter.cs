using System.Text.RegularExpressions;

namespace MOSMOS.Core.Text;

public enum CodeTokenKind
{
    Plain,
    Keyword,
    String,
    Comment,
    Number,
    Type,
    Function,
    Tag,
    Attribute,
    Property,
    DiffAdded,
    DiffRemoved,
    DiffHeader,
    Gutter,
    Header,
}

public readonly record struct CodeToken(CodeTokenKind Kind, string Text);

/// <summary>
/// Lightweight, language-tolerant tokenizer for chat code blocks and source previews. It is not a parser: it only
/// splits text into comments, strings, numbers, keywords, type names, call sites and tags so the chat view can colour
/// them without changing a single character of the copyable text.
/// </summary>
public static class SyntaxHighlighter
{
    private static readonly Dictionary<string, string> LanguageAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cs"] = "csharp", ["c#"] = "csharp", ["csharp"] = "csharp", ["dotnet"] = "csharp",
        ["js"] = "javascript", ["javascript"] = "javascript", ["jsx"] = "javascript", ["node"] = "javascript",
        ["ts"] = "typescript", ["typescript"] = "typescript", ["tsx"] = "typescript",
        ["py"] = "python", ["python"] = "python",
        ["xml"] = "xml", ["xaml"] = "xml", ["axaml"] = "xml", ["html"] = "xml", ["htm"] = "xml", ["svg"] = "xml",
        ["csproj"] = "xml", ["props"] = "xml", ["targets"] = "xml", ["config"] = "xml",
        ["json"] = "json", ["jsonc"] = "json",
        ["css"] = "css", ["scss"] = "css", ["less"] = "css",
        ["sql"] = "sql",
        ["yml"] = "yaml", ["yaml"] = "yaml",
        ["md"] = "markdown", ["markdown"] = "markdown",
        ["sh"] = "bash", ["bash"] = "bash", ["zsh"] = "bash", ["shell"] = "bash", ["console"] = "bash",
        ["ps1"] = "powershell", ["psm1"] = "powershell", ["psd1"] = "powershell", ["powershell"] = "powershell", ["pwsh"] = "powershell",
        ["diff"] = "diff", ["patch"] = "diff",
        ["c"] = "clike", ["h"] = "clike", ["cpp"] = "clike", ["c++"] = "clike", ["cc"] = "clike", ["hpp"] = "clike",
        ["java"] = "clike", ["go"] = "clike", ["golang"] = "clike", ["rs"] = "clike", ["rust"] = "clike",
        ["kt"] = "clike", ["kotlin"] = "clike", ["swift"] = "clike", ["php"] = "clike", ["clike"] = "clike",
        ["text"] = "plaintext", ["txt"] = "plaintext", ["plain"] = "plaintext", ["plaintext"] = "plaintext", ["log"] = "plaintext",
    };

    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
        "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
        "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
        "public", "readonly", "record", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static",
        "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe",
        "ushort", "using", "virtual", "void", "volatile", "while", "async", "await", "var", "dynamic", "nameof", "when",
        "where", "yield", "with", "init", "required", "global",
    };

    private static readonly HashSet<string> CLikeKeywords = new(StringComparer.Ordinal)
    {
        "auto", "bool", "break", "case", "catch", "char", "class", "const", "constexpr", "continue", "default", "defer",
        "delete", "do", "double", "else", "enum", "export", "extends", "extern", "false", "final", "finally", "float",
        "fn", "for", "friend", "func", "go", "goto", "if", "impl", "implements", "import", "in", "inline", "int",
        "interface", "let", "long", "loop", "make", "map", "match", "mod", "mutable", "namespace", "new", "nil", "null",
        "nullptr", "override", "package", "private", "protected", "pub", "public", "range", "readonly", "record", "return",
        "self", "short", "signed", "sizeof", "static", "struct", "super", "switch", "template", "this", "throw", "throws",
        "trait", "true", "try", "type", "typedef", "typename", "union", "unsigned", "use", "using", "var", "virtual", "void",
        "volatile", "where", "while", "yield", "async", "await", "chan", "crate", "abstract", "synchronized", "native",
    };

    private static readonly HashSet<string> ScriptKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "any", "as", "async", "await", "boolean", "break", "case", "catch", "class", "const", "constructor",
        "continue", "debugger", "declare", "default", "delete", "do", "else", "enum", "export", "extends", "false",
        "finally", "for", "from", "function", "get", "if", "implements", "import", "in", "infer", "instanceof", "interface",
        "is", "keyof", "let", "namespace", "never", "new", "null", "number", "of", "private", "protected", "public",
        "readonly", "return", "satisfies", "set", "static", "string", "super", "switch", "symbol", "this", "throw", "true",
        "try", "type", "typeof", "undefined", "unknown", "var", "void", "while", "with", "yield", "NaN", "Infinity",
    };

    private static readonly HashSet<string> PythonKeywords = new(StringComparer.Ordinal)
    {
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
        "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal",
        "not", "or", "pass", "raise", "return", "try", "while", "with", "yield", "match", "case", "self", "cls",
    };

    private static readonly HashSet<string> SqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "add", "all", "alter", "and", "any", "as", "asc", "between", "bigint", "by", "case", "cast", "char", "check",
        "column", "commit", "constraint", "create", "cross", "date", "datetime", "decimal", "default", "delete", "desc",
        "distinct", "drop", "else", "end", "exists", "false", "foreign", "from", "full", "group", "having", "if", "in",
        "index", "inner", "insert", "int", "integer", "into", "is", "join", "key", "left", "like", "limit", "not", "null",
        "numeric", "offset", "on", "or", "order", "outer", "primary", "references", "replace", "returning", "right",
        "rollback", "select", "set", "smallint", "table", "text", "then", "tinyint", "top", "transaction", "true", "union",
        "unique", "update", "values", "varchar", "view", "when", "where", "with",
    };

    private static readonly HashSet<string> ShellKeywords = new(StringComparer.Ordinal)
    {
        "if", "then", "else", "elif", "fi", "for", "while", "until", "do", "done", "case", "esac", "in", "function",
        "select", "time", "return", "exit", "export", "local", "readonly", "declare", "typeset", "set", "unset", "shift",
        "source", "alias", "echo", "printf", "test", "read", "trap", "eval", "exec", "true", "false",
    };

    private static readonly HashSet<string> PowerShellKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "begin", "break", "catch", "class", "continue", "data", "define", "do", "dynamicparam", "else", "elseif", "end",
        "enum", "exit", "filter", "finally", "for", "foreach", "from", "function", "hidden", "if", "in", "param",
        "process", "return", "static", "switch", "throw", "trap", "try", "until", "using", "var", "while", "workdir",
        "true", "false", "null",
    };

    private static readonly Regex CLikeRegex = new(
        @"(?<comment>//[^\n]*|/\*[\s\S]*?\*/)"
        + @"|(?<string>(?:\$@|@\$|@)""(?:""""|[^""])*""|""""(?:[^""]|""(?!""""))*""""|""(?:\\.|[^""\\\r\n])*""|'(?:\\.|[^'\\\r\n])+')"
        + @"|(?<preproc>^[ \t]*#[A-Za-z]+)"
        + @"|(?<number>\b(?:0[xX][0-9A-Fa-f_]+|0[bB][01_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?)[uUlLfFmMdD]*\b)"
        + @"|(?<word>\b[A-Za-z_][A-Za-z0-9_]*\b)",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex ScriptRegex = new(
        @"(?<comment>//[^\n]*|/\*[\s\S]*?\*/)"
        + @"|(?<string>`(?:\\[\s\S]|[^`\\])*`|""(?:\\.|[^""\\\r\n])*""|'(?:\\.|[^'\\\r\n])*')"
        + @"|(?<number>\b(?:0[xX][0-9A-Fa-f_]+|0[bB][01_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?)[nL]?\b)"
        + @"|(?<word>[A-Za-z_$][A-Za-z0-9_$]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PythonRegex = new(
        @"(?<comment>#[^\n]*)"
        + @"|(?<string>(?:[rRbBuUfF]{1,2})?(?:""""""[\s\S]*?""""""|'''[\s\S]*?'''|""(?:\\.|[^""\\\r\n])*""|'(?:\\.|[^'\\\r\n])*'))"
        + @"|(?<decorator>@[A-Za-z_][A-Za-z0-9_.]*)"
        + @"|(?<number>\b(?:0[xX][0-9A-Fa-f_]+|0[bB][01_]+|0[oO][0-7_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?)\b)"
        + @"|(?<word>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MarkupRegex = new(
        @"(?<comment><!--[\s\S]*?-->)"
        + @"|(?<meta><\?[\s\S]*?\?>|<!\[CDATA\[[\s\S]*?\]\]>|<![^>]*>)"
        + @"|(?<tag></?[A-Za-z_][A-Za-z0-9_:.\-]*|/?>)"
        + @"|(?<attr>[A-Za-z_][A-Za-z0-9_:.\-]*(?=\s*=))"
        + @"|(?<string>""[^""]*""|'[^']*')",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex JsonRegex = new(
        @"(?<comment>//[^\n]*|/\*[\s\S]*?\*/)"
        + @"|(?<string>""(?:\\.|[^""\\\r\n])*"")"
        + @"|(?<number>-?\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b)"
        + @"|(?<literal>\b(?:true|false|null)\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CssRegex = new(
        @"(?<comment>/\*[\s\S]*?\*/)"
        + @"|(?<string>""(?:\\.|[^""\\\r\n])*""|'(?:\\.|[^'\\\r\n])*')"
        + @"|(?<at>@[A-Za-z-]+)"
        + @"|(?<property>[A-Za-z-]+(?=\s*:))"
        + @"|(?<number>#[0-9A-Fa-f]{3,8}\b|-?\b\d+(?:\.\d+)?(?:px|em|rem|%|vh|vw|vmin|vmax|s|ms|deg|fr|pt|ch|ex)?\b)"
        + @"|(?<word>[A-Za-z-]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SqlRegex = new(
        @"(?<comment>--[^\n]*|/\*[\s\S]*?\*/)"
        + @"|(?<string>'(?:''|[^'])*'|""(?:""""|[^""])*"")"
        + @"|(?<number>\b\d+(?:\.\d+)?\b)"
        + @"|(?<word>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex YamlRegex = new(
        @"(?<string>""(?:\\.|[^""\\\n])*""|'(?:''|[^'\n])*')"
        + @"|(?<comment>#[^\n]*)"
        + @"|(?<key>^[ \t]*(?:-[ \t]+)?[A-Za-z0-9_.\-/]+(?=[ \t]*:))"
        + @"|(?<number>\b-?\d+(?:\.\d+)?\b)"
        + @"|(?<literal>\b(?:true|false|null|yes|no|on|off)\b)",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex ShellRegex = new(
        @"(?<string>""(?:\\.|[^""\\])*""|'[^']*')"
        + @"|(?<var>\$\{[A-Za-z_][A-Za-z0-9_]*\}|\$[A-Za-z_][A-Za-z0-9_]*|\$[0-9@#?*!$-])"
        + @"|(?<comment>#[^\n]*)"
        + @"|(?<word>[A-Za-z_][A-Za-z0-9_-]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PowerShellRegex = new(
        @"(?<comment><#[\s\S]*?#>|#[^\n]*)"
        + @"|(?<string>""(?:[^""`]|`.)*""|'(?:''|[^'])*')"
        + @"|(?<var>\$(?:\{[^}]*\}|[A-Za-z_][A-Za-z0-9_]*|[0-9@#?$!^&]))"
        + @"|(?<param>-[A-Za-z][A-Za-z0-9]*)"
        + @"|(?<word>[A-Za-z_][A-Za-z0-9_-]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MarkdownInlineRegex = new(
        @"(?<code>`[^`\n]+`)"
        + @"|(?<bold>\*\*[^*\n]+\*\*|__[^_\n]+__)"
        + @"|(?<link>\[[^\]\n]+\]\([^)\n]+\))"
        + @"|(?<list>^[ \t]*(?:[-*+]|\d+[.)])[ \t]+)"
        + @"|(?<quote>^[ \t]*>[^\n]*)",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex ReadFileLineRegex = new(
        @"^(?<gutter>[ \t]*\d+\| ?)(?<code>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return "plaintext";
        }

        var token = language.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)[0];
        if (token.StartsWith("language-", StringComparison.OrdinalIgnoreCase))
        {
            token = token[9..];
        }

        token = token.TrimStart('.');
        return LanguageAliases.TryGetValue(token, out var canonical) ? canonical : "plaintext";
    }

    public static string LanguageFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "plaintext";
        }

        var extension = Path.GetExtension(path.Trim());
        return extension.Length <= 1 ? "plaintext" : NormalizeLanguage(extension[1..]);
    }

    /// <summary>Short human-readable label for code block headers and the preview panel.</summary>
    public static string DisplayName(string? language, string? path = null)
    {
        var canonical = NormalizeLanguage(language);
        var hint = Path.GetExtension(path ?? string.Empty).TrimStart('.').ToLowerInvariant();
        if (hint.Length == 0 && !string.IsNullOrWhiteSpace(language))
        {
            hint = language.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)[0].TrimStart('.').ToLowerInvariant();
            if (hint.StartsWith("language-", StringComparison.OrdinalIgnoreCase))
            {
                hint = hint[9..];
            }
        }

        return canonical switch
        {
            "csharp" => "C#",
            "javascript" => "JavaScript",
            "typescript" => "TypeScript",
            "python" => "Python",
            "json" => hint == "jsonc" ? "JSONC" : "JSON",
            "css" => "CSS",
            "sql" => "SQL",
            "yaml" => "YAML",
            "markdown" => "Markdown",
            "bash" => "Bash",
            "powershell" => "PowerShell",
            "diff" => "Diff",
            "xml" => hint switch
            {
                "xaml" or "axaml" => "XAML",
                "csproj" or "props" or "targets" => "MSBuild",
                "html" or "htm" => "HTML",
                "svg" => "SVG",
                _ => "XML",
            },
            "clike" => hint switch
            {
                "c" or "h" => "C",
                "cpp" or "c++" or "cc" or "hpp" => "C++",
                "java" => "Java",
                "go" or "golang" => "Go",
                "rs" or "rust" => "Rust",
                "kt" or "kotlin" => "Kotlin",
                "swift" => "Swift",
                "php" => "PHP",
                _ => "C-family",
            },
            _ => "Plain text",
        };
    }

    public static bool IsHighlighted(string? language) => NormalizeLanguage(language) != "plaintext";

    public static IReadOnlyList<CodeToken> Tokenize(string? code, string? language)
    {
        if (string.IsNullOrEmpty(code))
        {
            return [];
        }

        return NormalizeLanguage(language) switch
        {
            "csharp" => TokenizeWithWords(code, CLikeRegex, CSharpKeywords),
            "javascript" or "typescript" => TokenizeWithWords(code, ScriptRegex, ScriptKeywords),
            "python" => TokenizeWithWords(code, PythonRegex, PythonKeywords),
            "xml" => TokenizeMarkup(code),
            "json" => TokenizeJson(code),
            "css" => TokenizeCss(code),
            "sql" => TokenizeWithWords(code, SqlRegex, SqlKeywords),
            "yaml" => TokenizeYaml(code),
            "markdown" => TokenizeMarkdown(code),
            "bash" => TokenizeWithWords(code, ShellRegex, ShellKeywords),
            "powershell" => TokenizeWithWords(code, PowerShellRegex, PowerShellKeywords, IsPowerShellCommand),
            "diff" => TokenizeDiff(code),
            "clike" => TokenizeWithWords(code, CLikeRegex, CLikeKeywords),
            _ => [new CodeToken(CodeTokenKind.Plain, code)],
        };
    }

    /// <summary>
    /// Tokenizes a tool result preview. Read-file output keeps its "File: ..." header and "N| " line-number gutters
    /// as dimmed tokens and highlights the source text after each gutter with the file's language.
    /// </summary>
    public static IReadOnlyList<CodeToken> TokenizeToolOutput(string? content, string? language, bool readFileOutput)
    {
        if (string.IsNullOrEmpty(content))
        {
            return [];
        }

        return readFileOutput ? TokenizeReadFileOutput(content, language) : Tokenize(content, language);
    }

    private static IReadOnlyList<CodeToken> TokenizeWithWords(
        string code,
        Regex pattern,
        HashSet<string> keywords,
        Func<string, bool>? isCommandWord = null)
    {
        var tokens = new List<CodeToken>();
        var offset = 0;
        foreach (Match match in pattern.Matches(code))
        {
            AddPlain(tokens, code[offset..match.Index]);
            if (match.Groups["word"].Success)
            {
                var word = match.Groups["word"].Value;
                var kind = keywords.Contains(word) ? CodeTokenKind.Keyword
                    : (isCommandWord?.Invoke(word) == true || IsCallSite(code, match.Index + match.Length)) ? CodeTokenKind.Function
                    : LooksLikeTypeName(word) ? CodeTokenKind.Type
                    : CodeTokenKind.Plain;
                tokens.Add(new CodeToken(kind, word));
            }
            else if (match.Groups["string"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.String, match.Value));
            }
            else if (match.Groups["comment"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Comment, match.Value));
            }
            else if (match.Groups["number"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Number, match.Value));
            }
            else if (match.Groups["literal"].Success || match.Groups["preproc"].Success || match.Groups["meta"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Keyword, match.Value));
            }
            else if (match.Groups["var"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Property, match.Value));
            }
            else if (match.Groups["decorator"].Success || match.Groups["param"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Attribute, match.Value));
            }
            else
            {
                tokens.Add(new CodeToken(CodeTokenKind.Plain, match.Value));
            }

            offset = match.Index + match.Length;
        }

        AddPlain(tokens, code[offset..]);
        return tokens;
    }

    private static bool IsPowerShellCommand(string word) =>
        word.Length > 3 && word.Contains('-', StringComparison.Ordinal) && char.IsUpper(word[0]);

    private static IReadOnlyList<CodeToken> TokenizeMarkup(string code)
    {
        var tokens = new List<CodeToken>();
        var offset = 0;
        foreach (Match match in MarkupRegex.Matches(code))
        {
            AddPlain(tokens, code[offset..match.Index]);
            var kind = match.Groups["comment"].Success ? CodeTokenKind.Comment
                : match.Groups["meta"].Success ? CodeTokenKind.Keyword
                : match.Groups["tag"].Success ? CodeTokenKind.Tag
                : match.Groups["attr"].Success ? CodeTokenKind.Attribute
                : CodeTokenKind.String;
            tokens.Add(new CodeToken(kind, match.Value));
            offset = match.Index + match.Length;
        }

        AddPlain(tokens, code[offset..]);
        return tokens;
    }

    private static IReadOnlyList<CodeToken> TokenizeJson(string code)
    {
        var tokens = new List<CodeToken>();
        var offset = 0;
        foreach (Match match in JsonRegex.Matches(code))
        {
            AddPlain(tokens, code[offset..match.Index]);
            if (match.Groups["string"].Success)
            {
                var kind = NextNonWhitespace(code, match.Index + match.Length) is ':' ? CodeTokenKind.Property : CodeTokenKind.String;
                tokens.Add(new CodeToken(kind, match.Value));
            }
            else if (match.Groups["comment"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Comment, match.Value));
            }
            else if (match.Groups["number"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Number, match.Value));
            }
            else
            {
                tokens.Add(new CodeToken(CodeTokenKind.Keyword, match.Value));
            }

            offset = match.Index + match.Length;
        }

        AddPlain(tokens, code[offset..]);
        return tokens;
    }

    private static IReadOnlyList<CodeToken> TokenizeCss(string code)
    {
        var tokens = new List<CodeToken>();
        var offset = 0;
        foreach (Match match in CssRegex.Matches(code))
        {
            AddPlain(tokens, code[offset..match.Index]);
            if (match.Groups["word"].Success)
            {
                tokens.Add(new CodeToken(IsCallSite(code, match.Index + match.Length) ? CodeTokenKind.Function : CodeTokenKind.Plain, match.Value));
            }
            else if (match.Groups["comment"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Comment, match.Value));
            }
            else if (match.Groups["string"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.String, match.Value));
            }
            else if (match.Groups["at"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Keyword, match.Value));
            }
            else if (match.Groups["property"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Property, match.Value));
            }
            else if (match.Groups["number"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Number, match.Value));
            }
            else
            {
                tokens.Add(new CodeToken(CodeTokenKind.Plain, match.Value));
            }

            offset = match.Index + match.Length;
        }

        AddPlain(tokens, code[offset..]);
        return tokens;
    }

    private static IReadOnlyList<CodeToken> TokenizeYaml(string code)
    {
        var tokens = new List<CodeToken>();
        var offset = 0;
        foreach (Match match in YamlRegex.Matches(code))
        {
            AddPlain(tokens, code[offset..match.Index]);
            if (match.Groups["key"].Success)
            {
                var raw = match.Value;
                var index = 0;
                while (index < raw.Length && (raw[index] == ' ' || raw[index] == '\t'))
                {
                    index++;
                }

                if (index > 0)
                {
                    tokens.Add(new CodeToken(CodeTokenKind.Plain, raw[..index]));
                }

                var keyPart = raw[index..];
                if (keyPart.StartsWith("- ", StringComparison.Ordinal) || keyPart.StartsWith("-\t", StringComparison.Ordinal))
                {
                    tokens.Add(new CodeToken(CodeTokenKind.Plain, keyPart[..2]));
                    keyPart = keyPart[2..];
                }

                tokens.Add(new CodeToken(CodeTokenKind.Property, keyPart));
            }
            else if (match.Groups["string"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.String, match.Value));
            }
            else if (match.Groups["comment"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Comment, match.Value));
            }
            else if (match.Groups["number"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Number, match.Value));
            }
            else if (match.Groups["literal"].Success)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Keyword, match.Value));
            }
            else
            {
                tokens.Add(new CodeToken(CodeTokenKind.Plain, match.Value));
            }

            offset = match.Index + match.Length;
        }

        AddPlain(tokens, code[offset..]);
        return tokens;
    }

    private static IReadOnlyList<CodeToken> TokenizeMarkdown(string code)
    {
        var tokens = new List<CodeToken>();
        var lines = code.Split('\n');
        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                tokens.Add(new CodeToken(CodeTokenKind.Keyword, line));
            }
            else if (trimmed.StartsWith('#'))
            {
                tokens.Add(new CodeToken(CodeTokenKind.Type, line));
            }
            else
            {
                var offset = 0;
                foreach (Match match in MarkdownInlineRegex.Matches(line))
                {
                    AddPlain(tokens, line[offset..match.Index]);
                    if (match.Groups["code"].Success) tokens.Add(new CodeToken(CodeTokenKind.String, match.Value));
                    else if (match.Groups["bold"].Success) tokens.Add(new CodeToken(CodeTokenKind.Type, match.Value));
                    else if (match.Groups["link"].Success) tokens.Add(new CodeToken(CodeTokenKind.Property, match.Value));
                    else if (match.Groups["list"].Success) tokens.Add(new CodeToken(CodeTokenKind.Attribute, match.Value));
                    else if (match.Groups["quote"].Success) tokens.Add(new CodeToken(CodeTokenKind.Comment, match.Value));
                    else tokens.Add(new CodeToken(CodeTokenKind.Plain, match.Value));
                    offset = match.Index + match.Length;
                }

                AddPlain(tokens, line[offset..]);
            }

            if (lineIndex < lines.Length - 1)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Plain, "\n"));
            }
        }

        return tokens;
    }

    private static IReadOnlyList<CodeToken> TokenizeDiff(string code)
    {
        var tokens = new List<CodeToken>();
        var lines = code.Split('\n');
        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex].TrimEnd('\r');
            var kind = line.StartsWith("+++", StringComparison.Ordinal)
                || line.StartsWith("---", StringComparison.Ordinal)
                || line.StartsWith("@@", StringComparison.Ordinal)
                || line.StartsWith("diff ", StringComparison.Ordinal)
                || line.StartsWith("index ", StringComparison.Ordinal)
                || line.StartsWith("new file", StringComparison.Ordinal)
                || line.StartsWith("deleted file", StringComparison.Ordinal)
                || line.StartsWith("\\ No newline", StringComparison.Ordinal)
                ? CodeTokenKind.DiffHeader
                : line.StartsWith('+') ? CodeTokenKind.DiffAdded
                : line.StartsWith('-') ? CodeTokenKind.DiffRemoved
                : CodeTokenKind.Plain;
            tokens.Add(new CodeToken(kind, line));
            if (lineIndex < lines.Length - 1)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Plain, "\n"));
            }
        }

        return tokens;
    }

    private static IReadOnlyList<CodeToken> TokenizeReadFileOutput(string content, string? language)
    {
        var tokens = new List<CodeToken>();
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var first = true;
        foreach (var line in lines)
        {
            if (!first)
            {
                tokens.Add(new CodeToken(CodeTokenKind.Plain, "\n"));
            }

            if (first && line.StartsWith("File: ", StringComparison.Ordinal))
            {
                tokens.Add(new CodeToken(CodeTokenKind.Header, line));
                first = false;
                continue;
            }

            first = false;
            var trimmed = line.Trim();
            if (trimmed.Length >= 2 && trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                tokens.Add(new CodeToken(CodeTokenKind.Comment, line));
                continue;
            }

            var match = ReadFileLineRegex.Match(line);
            if (!match.Success)
            {
                foreach (var token in Tokenize(line, language))
                {
                    tokens.Add(token);
                }

                continue;
            }

            tokens.Add(new CodeToken(CodeTokenKind.Gutter, match.Groups["gutter"].Value));
            var code = match.Groups["code"].Value;
            if (code.Length > 0)
            {
                foreach (var token in Tokenize(code, language))
                {
                    tokens.Add(token);
                }
            }
        }

        return tokens;
    }

    private static void AddPlain(List<CodeToken> tokens, string text)
    {
        if (text.Length > 0)
        {
            tokens.Add(new CodeToken(CodeTokenKind.Plain, text));
        }
    }

    private static bool IsCallSite(string code, int index)
    {
        var cursor = index;
        while (cursor < code.Length && (code[cursor] == ' ' || code[cursor] == '\t'))
        {
            cursor++;
        }

        return cursor < code.Length && code[cursor] == '(';
    }

    private static char NextNonWhitespace(string code, int index)
    {
        var cursor = index;
        while (cursor < code.Length && char.IsWhiteSpace(code[cursor]))
        {
            cursor++;
        }

        return cursor < code.Length ? code[cursor] : '\0';
    }

    private static bool LooksLikeTypeName(string word) =>
        word.Length > 1 && char.IsUpper(word[0]) && word.Any(char.IsLower);
}
