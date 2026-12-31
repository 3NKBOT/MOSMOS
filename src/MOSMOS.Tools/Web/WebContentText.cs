using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MOSMOS.Tools.Web;

/// <summary>Normalizes fragments taken from search-result HTML and converts full HTML pages into readable plain text.</summary>
public static partial class WebContentText
{
    public static string CleanInline(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return string.Empty;
        }

        var decoded = WebUtility.HtmlDecode(TagPattern().Replace(html, " "));
        return WhitespacePattern().Replace(decoded, " ").Trim();
    }

    public static string ExtractReadableText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var text = CommentPattern().Replace(html, " ");
        text = ScriptStylePattern().Replace(text, " ");
        text = UnclosedScriptStylePattern().Replace(text, " ");
        text = HeadPattern().Replace(text, " ");
        text = BreakPattern().Replace(text, "\n");
        text = BlockEndPattern().Replace(text, "\n");
        text = TagPattern().Replace(text, " ");
        text = WebUtility.HtmlDecode(text);

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var output = new StringBuilder();
        var blankPending = false;
        foreach (var rawLine in lines)
        {
            var line = WhitespacePattern().Replace(rawLine, " ").Trim();
            if (line.Length == 0)
            {
                if (output.Length > 0)
                {
                    blankPending = true;
                }

                continue;
            }

            if (output.Length > 0)
            {
                output.Append('\n');
                if (blankPending)
                {
                    output.Append('\n');
                }
            }

            output.Append(line);
            blankPending = false;
        }

        return output.ToString();
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline, 2000)]
    private static partial Regex CommentPattern();

    [GeneratedRegex(@"<(script|style|noscript|svg|template)\b[^>]*>.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex ScriptStylePattern();

    [GeneratedRegex(@"<(script|style|noscript|template)\b[^>]*>.*\z", RegexOptions.Singleline | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex UnclosedScriptStylePattern();

    [GeneratedRegex(@"<head\b[^>]*>.*?</head\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex HeadPattern();

    [GeneratedRegex(@"<\s*br\s*/?\s*>|<\s*hr\b[^>]*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex BreakPattern();

    [GeneratedRegex(@"<\s*/\s*(p|div|li|ul|ol|tr|table|h[1-6]|section|article|header|footer|pre|blockquote|td|th|dt|dd|figure|figcaption|main|nav|aside)\s*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex BlockEndPattern();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.Singleline, 2000)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"[ \t\f\v\u00A0]+", RegexOptions.None, 2000)]
    private static partial Regex WhitespacePattern();
}
