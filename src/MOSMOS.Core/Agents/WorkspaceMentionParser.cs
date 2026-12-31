using System.Text.RegularExpressions;

namespace MOSMOS.Core.Agents;

public sealed record WorkspaceMentions(
    IReadOnlyList<string> FilePaths,
    IReadOnlyList<string> Symbols,
    int Omitted = 0);

/// <summary>
/// Extracts @file and @symbol references from chat text. Paths may be quoted with double quotes to include spaces;
/// email-like text and escaped \@ sequences are ignored.
/// </summary>
public static partial class WorkspaceMentionParser
{
    public const int MaxMentions = 16;
    public const int MaxMentionLength = 260;

    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".fs", ".vb", ".xaml", ".axaml", ".csproj", ".fsproj", ".vbproj", ".props", ".targets", ".sln",
        ".slnx", ".json", ".jsonc", ".md", ".mdx", ".txt", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg",
        ".conf", ".editorconfig", ".css", ".scss", ".sass", ".less", ".html", ".htm", ".razor", ".cshtml",
        ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".vue", ".svelte", ".py", ".rb", ".go", ".rs", ".java",
        ".kt", ".kts", ".swift", ".php", ".c", ".h", ".cpp", ".cc", ".cxx", ".hpp", ".hh", ".sh", ".bash",
        ".zsh", ".ps1", ".psm1", ".psd1", ".bat", ".cmd", ".sql", ".graphql", ".gql", ".proto",
    };

    public static WorkspaceMentions Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new WorkspaceMentions([], []);
        }

        var files = new List<string>();
        var symbols = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var omitted = 0;
        var position = 0;

        while (position < text.Length)
        {
            var at = text.IndexOf('@', position);
            if (at < 0)
            {
                break;
            }

            position = at + 1;
            if (at > 0 && (IsWordCharacter(text[at - 1]) || text[at - 1] == '\\'))
            {
                continue;
            }

            var start = at + 1;
            string candidate;
            if (start < text.Length && text[start] == '"')
            {
                var close = text.IndexOf('"', start + 1);
                if (close < 0)
                {
                    break;
                }

                candidate = text[(start + 1)..close].Trim();
                position = close + 1;
            }
            else
            {
                var end = start;
                while (end < text.Length && !char.IsWhiteSpace(text[end]) && !IsDelimiter(text[end]))
                {
                    end++;
                }

                candidate = text[start..end].TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '>', '"', '\'');
                position = end;
            }

            if (candidate.Length == 0 || candidate.Length > MaxMentionLength || candidate.Any(char.IsControl))
            {
                continue;
            }

            var isFile = IsFileLike(candidate);
            if (!isFile && !SymbolPattern().IsMatch(candidate))
            {
                continue;
            }

            var key = (isFile ? "F:" : "S:") + candidate;
            if (!seen.Add(key))
            {
                continue;
            }

            if (files.Count + symbols.Count >= MaxMentions)
            {
                omitted++;
                continue;
            }

            if (isFile)
            {
                files.Add(candidate);
            }
            else
            {
                symbols.Add(candidate);
            }
        }

        return new WorkspaceMentions(files, symbols, omitted);
    }

    private static bool IsFileLike(string candidate)
    {
        if (candidate.Contains('/') || candidate.Contains('\\') || candidate.StartsWith('.'))
        {
            return true;
        }

        var dot = candidate.LastIndexOf('.');
        return dot > 0 && FileExtensions.Contains(candidate[dot..]);
    }

    private static bool IsWordCharacter(char value) =>
        char.IsLetterOrDigit(value) || value is '_' or '.' or '-' or '+' or '@';

    private static bool IsDelimiter(char value) =>
        value is ',' or ';' or ':' or '!' or '?' or '(' or ')' or '[' or ']' or '{' or '}' or '<' or '>' or '"' or '\'' or '`';

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolPattern();
}
