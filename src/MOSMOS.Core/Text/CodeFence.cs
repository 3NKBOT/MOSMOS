namespace MOSMOS.Core.Text;

/// <summary>One span of a markdown message: prose or a fenced code block.</summary>
public readonly record struct MessageSegment(bool IsCode, string Language, string Text);

/// <summary>
/// Splits chat prose into plain text and triple-backtick / triple-tilde fenced code blocks. An unclosed fence runs to
/// the end of the message. Fence markers stay out of the returned text so code blocks can render as standalone blocks.
/// </summary>
public static class CodeFence
{
    public static IReadOnlyList<MessageSegment> Split(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return [];
        }

        var normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (!lines.Any(line => TryOpenFence(line, out _, out _, out _)))
        {
            return [new MessageSegment(false, string.Empty, content)];
        }

        var segments = new List<MessageSegment>();
        var prose = new List<string>();

        void FlushProse()
        {
            if (prose.Count == 0)
            {
                return;
            }

            var text = string.Join("\n", prose).Trim('\n');
            prose.Clear();
            if (text.Length > 0)
            {
                segments.Add(new MessageSegment(false, string.Empty, text));
            }
        }

        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index];
            if (!TryOpenFence(line, out var marker, out var markerLength, out var info))
            {
                prose.Add(line);
                index++;
                continue;
            }

            FlushProse();
            var code = new List<string>();
            index++;
            while (index < lines.Length && !IsClosingFence(lines[index], marker, markerLength))
            {
                code.Add(lines[index]);
                index++;
            }

            if (index < lines.Length)
            {
                index++;
            }

            segments.Add(new MessageSegment(
                true,
                SyntaxHighlighter.NormalizeLanguage(info),
                string.Join("\n", code)));
        }

        FlushProse();
        return segments;
    }

    private static bool TryOpenFence(string line, out char marker, out int markerLength, out string info)
    {
        marker = '\0';
        markerLength = 0;
        info = string.Empty;

        var trimmed = line.TrimStart(' ');
        if (line.Length - trimmed.Length > 3 || trimmed.Length < 3)
        {
            return false;
        }

        marker = trimmed[0];
        if (marker is not ('`' or '~'))
        {
            return false;
        }

        while (markerLength < trimmed.Length && trimmed[markerLength] == marker)
        {
            markerLength++;
        }

        if (markerLength < 3)
        {
            return false;
        }

        info = trimmed[markerLength..].Trim();
        return marker != '`' || !info.Contains('`', StringComparison.Ordinal);
    }

    private static bool IsClosingFence(string line, char marker, int minimumLength)
    {
        var trimmed = line.TrimStart(' ');
        if (line.Length - trimmed.Length > 3)
        {
            return false;
        }

        var length = 0;
        while (length < trimmed.Length && trimmed[length] == marker)
        {
            length++;
        }

        return length >= minimumLength && trimmed[length..].Trim().Length == 0;
    }
}
