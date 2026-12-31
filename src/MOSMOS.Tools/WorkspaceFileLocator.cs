namespace MOSMOS.Tools;

/// <summary>
/// Finds the workspace-relative path a loosely mentioned file name refers to, such as a bare file name in chat prose
/// ("main.cpp") whose real path is nested ("firmware/src/main.cpp"). Never leaves the workspace and never follows links.
/// </summary>
public static class WorkspaceFileLocator
{
    private const int MaximumVisitedFiles = 50_000;

    /// <summary>
    /// Returns the workspace-relative path whose trailing segments match <paramref name="candidate"/> (case-insensitive),
    /// choosing the shallowest match, or null when the candidate is absolute, already exists at the workspace root, or
    /// has no match.
    /// </summary>
    public static string? FindRelativePath(string? workspaceRoot, string? candidate, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        var trimmed = candidate.Trim();
        if (trimmed.Contains('\0') || trimmed.Contains(':') || Path.IsPathRooted(trimmed))
        {
            return null;
        }

        var normalized = Normalize(trimmed);
        if (normalized.Length == 0
            || normalized == ".."
            || normalized.StartsWith("../", StringComparison.Ordinal)
            || normalized.EndsWith("/..", StringComparison.Ordinal)
            || normalized.Contains("/../", StringComparison.Ordinal))
        {
            return null;
        }

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
            if (!Directory.Exists(root))
            {
                return null;
            }

            if (File.Exists(Path.Combine(root, normalized)))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var suffix = "/" + normalized;
        string? best = null;
        var bestDepth = int.MaxValue;
        var visited = 0;
        var skipped = 0;
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            foreach (var file in WorkspaceEnumeration.EnumerateFiles(directory, ref skipped))
            {
                if (++visited > MaximumVisitedFiles)
                {
                    return best;
                }

                var relative = WorkspaceEnumeration.ToRelative(root, file);
                if (!relative.Equals(normalized, StringComparison.OrdinalIgnoreCase)
                    && !relative.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var depth = CountSeparators(relative);
                if (best is null
                    || depth < bestDepth
                    || (depth == bestDepth && string.Compare(relative, best, StringComparison.OrdinalIgnoreCase) < 0))
                {
                    best = relative;
                    bestDepth = depth;
                }
            }

            foreach (var subdirectory in WorkspaceEnumeration.EnumerateDirectories(directory, includeIgnored: false, ref skipped))
            {
                pending.Push(subdirectory);
            }
        }

        return best;
    }

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.Trim('/');
    }

    private static int CountSeparators(string path)
    {
        var count = 0;
        foreach (var ch in path)
        {
            if (ch == '/')
            {
                count++;
            }
        }

        return count;
    }
}
