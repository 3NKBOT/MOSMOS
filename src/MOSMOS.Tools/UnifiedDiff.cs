using System.Text;
using System.Text.RegularExpressions;

namespace MOSMOS.Tools;

public enum UnifiedDiffLineKind
{
    FileHeader,
    HunkHeader,
    Context,
    Added,
    Removed,
    NoNewline,
}

public sealed record UnifiedDiffLine(UnifiedDiffLineKind Kind, string Text);

/// <summary>
/// One unified-diff line with its 1-based old/new file line numbers where they apply. <see cref="Text"/> has the
/// leading diff marker removed for context, added and removed lines, and the full raw text for headers and notes.
/// </summary>
public sealed record UnifiedDiffNumberedLine(
    UnifiedDiffLineKind Kind,
    string Text,
    int? OldLine,
    int? NewLine);

/// <summary>
/// Line-based unified diff engine used for change inspection in tools and the desktop diff viewer. It produces
/// standard <c>---</c>/<c>+++</c>/<c>@@</c> output, shows creation and deletion with <c>/dev/null</c>, and falls back
/// to one replace-all hunk for pathologically large changed regions so memory stays bounded.
/// </summary>
public static class UnifiedDiff
{
    private const int MaximumLcsCells = 4_000_000;

    private enum EditKind
    {
        Equal,
        Delete,
        Insert,
    }

    private readonly record struct Edit(EditKind Kind, string Text);

    public static string Generate(string? oldText, string? newText, string relativePath, int contextLines = 3)
    {
        if (oldText is null && newText is null)
        {
            return string.Empty;
        }

        if (string.Equals(oldText ?? string.Empty, newText ?? string.Empty, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        contextLines = Math.Max(0, contextLines);
        var path = string.IsNullOrWhiteSpace(relativePath) ? "file" : relativePath.Replace('\\', '/').TrimStart('/');
        string[] oldLines = oldText is null ? [] : SplitDiffLines(oldText);
        string[] newLines = newText is null ? [] : SplitDiffLines(newText);

        var edits = BuildEdits(oldLines, newLines);
        var builder = new StringBuilder();
        builder.Append("--- ").Append(oldText is null ? "/dev/null" : "a/" + path).Append('\n');
        builder.Append("+++ ").Append(newText is null ? "/dev/null" : "b/" + path).Append('\n');

        var changeIndices = new List<int>();
        for (var index = 0; index < edits.Count; index++)
        {
            if (edits[index].Kind != EditKind.Equal)
            {
                changeIndices.Add(index);
            }
        }

        if (changeIndices.Count == 0)
        {
            return string.Empty;
        }

        var oldAtStart = new int[edits.Count + 1];
        var newAtStart = new int[edits.Count + 1];
        for (var index = 0; index < edits.Count; index++)
        {
            oldAtStart[index + 1] = oldAtStart[index] + (edits[index].Kind != EditKind.Insert ? 1 : 0);
            newAtStart[index + 1] = newAtStart[index] + (edits[index].Kind != EditKind.Delete ? 1 : 0);
        }

        var groupStart = 0;
        while (groupStart < changeIndices.Count)
        {
            var groupEnd = groupStart;
            while (groupEnd + 1 < changeIndices.Count
                && changeIndices[groupEnd + 1] - changeIndices[groupEnd] - 1 <= contextLines * 2)
            {
                groupEnd++;
            }

            var hunkStart = Math.Max(0, changeIndices[groupStart] - contextLines);
            var hunkEndExclusive = Math.Min(edits.Count, changeIndices[groupEnd] + contextLines + 1);
            var oldCount = oldAtStart[hunkEndExclusive] - oldAtStart[hunkStart];
            var newCount = newAtStart[hunkEndExclusive] - newAtStart[hunkStart];
            var oldStart = oldCount > 0 ? oldAtStart[hunkStart] + 1 : oldAtStart[hunkStart];
            var newStart = newCount > 0 ? newAtStart[hunkStart] + 1 : newAtStart[hunkStart];

            builder.Append("@@ -").Append(oldStart).Append(',').Append(oldCount)
                .Append(" +").Append(newStart).Append(',').Append(newCount).Append(" @@\n");

            for (var index = hunkStart; index < hunkEndExclusive; index++)
            {
                var edit = edits[index];
                builder.Append(edit.Kind switch
                {
                    EditKind.Insert => '+',
                    EditKind.Delete => '-',
                    _ => ' ',
                });
                builder.Append(edit.Text).Append('\n');
            }

            groupStart = groupEnd + 1;
        }

        return builder.ToString();
    }

    /// <summary>Counts added and removed lines in a generated unified diff (ignores file headers).</summary>
    public static (int Added, int Removed) CountChanges(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
        {
            return (0, 0);
        }

        var added = 0;
        var removed = 0;
        using var reader = new StringReader(unifiedDiff);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("+++ ", StringComparison.Ordinal) || line.StartsWith("--- ", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith('+'))
            {
                added++;
            }
            else if (line.StartsWith('-'))
            {
                removed++;
            }
        }

        return (added, removed);
    }

    private static readonly Regex HunkHeaderPattern = new(
        @"^@@ -(?<old>\d+)(?:,\d+)? \+(?<new>\d+)(?:,\d+)? @@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<UnifiedDiffLine> Parse(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
        {
            return [];
        }

        var lines = new List<UnifiedDiffLine>();
        using var reader = new StringReader(unifiedDiff);
        while (reader.ReadLine() is { } line)
        {
            var kind = line switch
            {
                _ when line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal) => UnifiedDiffLineKind.FileHeader,
                _ when line.StartsWith("@@", StringComparison.Ordinal) => UnifiedDiffLineKind.HunkHeader,
                _ when line.StartsWith('+') => UnifiedDiffLineKind.Added,
                _ when line.StartsWith('-') => UnifiedDiffLineKind.Removed,
                _ when line.StartsWith('\\') => UnifiedDiffLineKind.NoNewline,
                _ => UnifiedDiffLineKind.Context,
            };
            lines.Add(new UnifiedDiffLine(kind, line));
        }

        return lines;
    }

    /// <summary>
    /// Parses a unified diff and resolves old/new line numbers from each hunk header so an inline review can show a
    /// line gutter. Context lines advance both counters, added lines advance only the new file and removed lines only
    /// the old file.
    /// </summary>
    public static IReadOnlyList<UnifiedDiffNumberedLine> ParseNumbered(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
        {
            return [];
        }

        var result = new List<UnifiedDiffNumberedLine>();
        var oldLine = 0;
        var newLine = 0;
        using var reader = new StringReader(unifiedDiff);
        while (reader.ReadLine() is { } line)
        {
            var kind = line switch
            {
                _ when line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal) => UnifiedDiffLineKind.FileHeader,
                _ when line.StartsWith("@@", StringComparison.Ordinal) => UnifiedDiffLineKind.HunkHeader,
                _ when line.StartsWith('+') => UnifiedDiffLineKind.Added,
                _ when line.StartsWith('-') => UnifiedDiffLineKind.Removed,
                _ when line.StartsWith('\\') => UnifiedDiffLineKind.NoNewline,
                _ => UnifiedDiffLineKind.Context,
            };

            switch (kind)
            {
                case UnifiedDiffLineKind.FileHeader:
                    result.Add(new UnifiedDiffNumberedLine(kind, line, null, null));
                    break;

                case UnifiedDiffLineKind.HunkHeader:
                    var match = HunkHeaderPattern.Match(line);
                    if (match.Success)
                    {
                        oldLine = int.Parse(match.Groups["old"].Value, System.Globalization.CultureInfo.InvariantCulture);
                        newLine = int.Parse(match.Groups["new"].Value, System.Globalization.CultureInfo.InvariantCulture);
                    }

                    result.Add(new UnifiedDiffNumberedLine(kind, line, null, null));
                    break;

                case UnifiedDiffLineKind.Added:
                    result.Add(new UnifiedDiffNumberedLine(kind, line.Length > 0 ? line[1..] : string.Empty, null, newLine));
                    newLine++;
                    break;

                case UnifiedDiffLineKind.Removed:
                    result.Add(new UnifiedDiffNumberedLine(kind, line.Length > 0 ? line[1..] : string.Empty, oldLine, null));
                    oldLine++;
                    break;

                case UnifiedDiffLineKind.Context:
                    result.Add(new UnifiedDiffNumberedLine(kind, line.Length > 0 ? line[1..] : string.Empty, oldLine, newLine));
                    oldLine++;
                    newLine++;
                    break;

                default:
                    result.Add(new UnifiedDiffNumberedLine(kind, line, null, null));
                    break;
            }
        }

        return result;
    }

    private static IReadOnlyList<Edit> BuildEdits(string[] oldLines, string[] newLines)
    {
        var prefix = 0;
        var maxPrefix = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < maxPrefix && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        var oldEnd = oldLines.Length;
        var newEnd = newLines.Length;
        while (oldEnd > prefix && newEnd > prefix && string.Equals(oldLines[oldEnd - 1], newLines[newEnd - 1], StringComparison.Ordinal))
        {
            oldEnd--;
            newEnd--;
        }

        var edits = new List<Edit>(oldLines.Length + newLines.Length);
        for (var index = 0; index < prefix; index++)
        {
            edits.Add(new Edit(EditKind.Equal, oldLines[index]));
        }

        var oldMiddle = oldEnd - prefix;
        var newMiddle = newEnd - prefix;
        if (oldMiddle == 0)
        {
            for (var index = prefix; index < newEnd; index++)
            {
                edits.Add(new Edit(EditKind.Insert, newLines[index]));
            }
        }
        else if (newMiddle == 0)
        {
            for (var index = prefix; index < oldEnd; index++)
            {
                edits.Add(new Edit(EditKind.Delete, oldLines[index]));
            }
        }
        else if ((long)oldMiddle * newMiddle > MaximumLcsCells)
        {
            // Bounded fallback: present the region as a full replacement rather than allocating a huge table.
            for (var index = prefix; index < oldEnd; index++)
            {
                edits.Add(new Edit(EditKind.Delete, oldLines[index]));
            }

            for (var index = prefix; index < newEnd; index++)
            {
                edits.Add(new Edit(EditKind.Insert, newLines[index]));
            }
        }
        else
        {
            var table = new int[oldMiddle + 1, newMiddle + 1];
            for (var i = oldMiddle - 1; i >= 0; i--)
            {
                for (var j = newMiddle - 1; j >= 0; j--)
                {
                    table[i, j] = string.Equals(oldLines[prefix + i], newLines[prefix + j], StringComparison.Ordinal)
                        ? table[i + 1, j + 1] + 1
                        : Math.Max(table[i + 1, j], table[i, j + 1]);
                }
            }

            var oi = 0;
            var nj = 0;
            while (oi < oldMiddle && nj < newMiddle)
            {
                if (string.Equals(oldLines[prefix + oi], newLines[prefix + nj], StringComparison.Ordinal))
                {
                    edits.Add(new Edit(EditKind.Equal, oldLines[prefix + oi]));
                    oi++;
                    nj++;
                }
                else if (table[oi + 1, nj] >= table[oi, nj + 1])
                {
                    edits.Add(new Edit(EditKind.Delete, oldLines[prefix + oi]));
                    oi++;
                }
                else
                {
                    edits.Add(new Edit(EditKind.Insert, newLines[prefix + nj]));
                    nj++;
                }
            }

            while (oi < oldMiddle)
            {
                edits.Add(new Edit(EditKind.Delete, oldLines[prefix + oi]));
                oi++;
            }

            while (nj < newMiddle)
            {
                edits.Add(new Edit(EditKind.Insert, newLines[prefix + nj]));
                nj++;
            }
        }

        for (var index = oldEnd; index < oldLines.Length; index++)
        {
            edits.Add(new Edit(EditKind.Equal, oldLines[index]));
        }

        return edits;
    }

    private static string[] SplitDiffLines(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var parts = normalized.Split('\n');
        var count = parts.Length;
        if (count > 0 && parts[count - 1].Length == 0)
        {
            count--;
        }

        var lines = new string[count];
        Array.Copy(parts, lines, count);
        return lines;
    }
}
