using System.Text;

namespace MOSMOS.Core.Rendering;

/// <summary>
/// Normalizes incomplete Markdown structures during token-by-token streaming
/// (such as unclosed fenced code blocks) so partial content renders cleanly.
/// </summary>
public static class StreamingMarkdownBuffer
{
    public static string PrepareForStreaming(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return string.Empty;
        }

        var lines = markdown.Split('\n');
        string? openFence = null;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.TrimStart();
            if (openFence is null)
            {
                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    openFence = "```";
                }
                else if (trimmed.StartsWith("~~~", StringComparison.Ordinal))
                {
                    openFence = "~~~";
                }
            }
            else if (trimmed.StartsWith(openFence, StringComparison.Ordinal))
            {
                openFence = null;
            }
        }

        if (openFence is null)
        {
            return markdown;
        }

        var sb = new StringBuilder(markdown.Length + 8);
        sb.Append(markdown);
        if (!markdown.EndsWith('\n'))
        {
            sb.Append('\n');
        }
        sb.Append(openFence);
        return sb.ToString();
    }
}
