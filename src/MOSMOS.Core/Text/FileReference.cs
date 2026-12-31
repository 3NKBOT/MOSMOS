using System.Globalization;

namespace MOSMOS.Core.Text;

/// <summary>
/// A file path mentioned in chat, optionally followed by a 1-based line and column ("src/Foo.cs:42:7").
/// </summary>
public readonly record struct FileReference(string Path, int? Line = null, int? Column = null)
{
    /// <summary>Extensions recognized as clickable file names without a directory separator.</summary>
    public const string KnownExtensionPattern =
        "cs|csproj|sln|xaml|axaml|json|jsonc|md|txt|xml|html|htm|css|scss|less|js|jsx|ts|tsx|py|rs|cpp|cc|cxx|"
        + "h|hpp|java|go|rb|php|kt|swift|sql|sh|bash|ps1|psm1|bat|cmd|yaml|yml|toml|ini|cfg|conf|props|targets|"
        + "razor|cshtml|vue|svg|csv|png|jpg|jpeg|webp|gif|log|lock|gradle|proto";

    private static readonly HashSet<string> KnownExtensions = new(
        KnownExtensionPattern.Split('|'),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ImageExtensions = new(
        ["png", "jpg", "jpeg", "webp", "gif"],
        StringComparer.OrdinalIgnoreCase);

    public string DisplayTarget => Column is not null
        ? $"{Path}:{Line}:{Column}"
        : Line is not null
            ? $"{Path}:{Line}"
            : Path;

    public bool IsImage => LooksLikeImage(Path);

    public static bool LooksLikeImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var extension = System.IO.Path.GetExtension(path.Trim());
        return extension.Length > 1 && ImageExtensions.Contains(extension[1..]);
    }

    /// <summary>True when the text looks like a file path rather than ordinary inline code.</summary>
    public static bool LooksLikePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            return true;
        }

        var extension = System.IO.Path.GetExtension(trimmed);
        return extension.Length > 1 && KnownExtensions.Contains(extension[1..]);
    }

    public static bool TryParse(string? token, out FileReference reference) =>
        TryParse(token, out reference, out _);

    /// <summary>
    /// Parses a chat path token such as "src/Foo.cs:42", "C:\src\Foo.cs:42:7" or a backticked path.
    /// <paramref name="trailing"/> receives sentence punctuation that was peeled off the token so callers can keep it.
    /// </summary>
    public static bool TryParse(string? token, out FileReference reference, out string trailing)
    {
        reference = default;
        trailing = string.Empty;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var text = token.Trim();
        var rawPath = text.Length >= 2 && text[0] == '`' && text[^1] == '`' ? text[1..^1].Trim() : text;
        if (rawPath.Length == 2 && char.IsLetter(rawPath[0]) && rawPath[1] == ':')
        {
            return false;
        }

        if (text.Length >= 2 && text[0] == '`' && text[^1] == '`')
        {
            text = text[1..^1].Trim();
            text = TrimTail(text, out _);
        }
        else
        {
            text = TrimTail(text, out trailing);
        }

        if (text.Length == 0 || text.Contains('\0') || text.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        int? line = null;
        int? column = null;
        if (TrySplitTrailingNumber(text, out var last, out var beforeLast))
        {
            if (TrySplitTrailingNumber(beforeLast, out var previous, out var beforePrevious))
            {
                line = previous;
                column = last;
                text = beforePrevious;
            }
            else
            {
                line = last;
                text = beforeLast;
            }
        }

        text = TrimTail(text, out var pathTail);
        if (pathTail.Length > 0)
        {
            trailing = pathTail + trailing;
        }

        if (text.Length == 0
            || (text.Length == 2 && char.IsLetter(text[0]) && text[1] == ':'))
        {
            return false;
        }

        reference = new FileReference(text, line, column);
        return true;
    }

    private static bool TrySplitTrailingNumber(string text, out int value, out string before)
    {
        value = 0;
        before = text;
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || colon == text.Length - 1)
        {
            return false;
        }

        var suffix = text[(colon + 1)..];
        if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out value) || value <= 0)
        {
            return false;
        }

        before = text[..colon];
        return true;
    }

    private static string TrimTail(string text, out string trailing)
    {
        var end = text.Length;
        while (end > 0)
        {
            var ch = text[end - 1];
            if (ch is '.' or ',' or ';' or ':' or '"' or '\'')
            {
                end--;
                continue;
            }

            if (ch is ')' or ']' or '}')
            {
                var open = ch == ')' ? '(' : ch == ']' ? '[' : '{';
                var segment = text[..end];
                if (Count(segment, ch) > Count(segment, open))
                {
                    end--;
                    continue;
                }
            }

            break;
        }

        trailing = text[end..];
        return text[..end].TrimEnd();
    }

    private static int Count(string text, char value)
    {
        var count = 0;
        foreach (var ch in text)
        {
            if (ch == value)
            {
                count++;
            }
        }

        return count;
    }
}
