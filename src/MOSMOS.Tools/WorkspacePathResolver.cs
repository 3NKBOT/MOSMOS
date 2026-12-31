namespace MOSMOS.Tools;

/// <summary>
/// Workspace boundary enforcement. Every path a tool receives is normalized and checked so that it stays inside the
/// authorized workspace root. The resolver rejects traversal (".."), drive/UNC escapes, alternate data streams, Windows
/// reserved device names, and symbolic links or junctions anywhere along the path (a link could otherwise redirect a
/// read outside the workspace). Comparisons are case-insensitive on Windows.
/// </summary>
public sealed class WorkspacePathResolver
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly string _root;
    private readonly StringComparison _comparison;

    public WorkspacePathResolver(string workspaceRoot, bool allowOutsideWorkspace = false)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Path.IsPathFullyQualified(workspaceRoot))
        {
            throw new WorkspaceAccessException("The workspace root must be an absolute path.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(workspaceRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspaceAccessException($"The workspace root '{workspaceRoot}' is not a valid path: {ex.Message}");
        }

        if (!Directory.Exists(fullPath))
        {
            throw new WorkspaceAccessException($"The workspace root '{fullPath}' does not exist or is not a directory.");
        }

        _root = Path.TrimEndingDirectorySeparator(fullPath);
        _comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        AllowOutsideWorkspace = allowOutsideWorkspace;
    }

    /// <summary>Canonical absolute workspace root without a trailing separator (except for a drive root).</summary>
    public string Root => _root;

    /// <summary>
    /// True when this resolver accepts absolute paths (and relative paths that escape the workspace root), as used by
    /// general chat with full file access. Segment validation and reparse-point checks still apply to every path.
    /// </summary>
    public bool AllowOutsideWorkspace { get; }

    /// <summary>True when the given full path is the workspace root or a descendant of it.</summary>
    public bool IsInsideRoot(string fullPath)
    {
        if (string.Equals(fullPath, _root, _comparison))
        {
            return true;
        }

        var prefix = _root.EndsWith(Path.DirectorySeparatorChar) ? _root : _root + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, _comparison);
    }

    /// <summary>
    /// Display/record path for a resolved file: workspace-relative when it is inside the root, otherwise the
    /// normalized absolute path with forward slashes (used for full-access external edits and change records).
    /// </summary>
    public string ToRelativeOrAbsolute(string fullPath)
    {
        if (IsInsideRoot(fullPath))
        {
            return WorkspaceEnumeration.ToRelative(_root, fullPath);
        }

        return Path.GetFullPath(fullPath).Replace('\\', '/');
    }

    /// <summary>
    /// Resolves a relative (or absolute) path. Under the default boundary the path must stay inside the workspace
    /// root; with <see cref="AllowOutsideWorkspace"/> arbitrary absolute paths are accepted. Every segment is still
    /// validated and existing components are checked for reparse points.
    /// </summary>
    public string Resolve(string? path)
    {
        var raw = path?.Trim() ?? string.Empty;
        if (raw.Length == 0)
        {
            raw = ".";
        }

        if (raw.Contains('\0'))
        {
            throw new WorkspaceAccessException("The path contains a null character.");
        }

        string combined;
        try
        {
            combined = Path.IsPathRooted(raw)
                ? Path.GetFullPath(raw)
                : Path.GetFullPath(Path.Combine(_root, raw));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspaceAccessException($"The path '{raw}' is not valid: {ex.Message}");
        }

        var relative = Path.GetRelativePath(_root, combined);
        if (!AllowOutsideWorkspace)
        {
            if (!IsInsideRoot(combined))
            {
                throw new WorkspaceAccessException($"Access denied: '{raw}' resolves outside the authorized workspace.");
            }
        }

        if (relative == ".")
        {
            return _root;
        }

        var validationStart = _root;
        var validationRelative = relative;
        var escapesRoot = relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal)
            || Path.IsPathRooted(relative);
        if (escapesRoot)
        {
            if (!AllowOutsideWorkspace)
            {
                throw new WorkspaceAccessException($"Access denied: '{raw}' resolves outside the authorized workspace.");
            }

            validationStart = Path.GetPathRoot(combined) ?? string.Empty;
            validationRelative = validationStart.Length == 0
                ? combined
                : Path.GetRelativePath(validationStart, combined);
            if (validationRelative == ".")
            {
                return combined;
            }
        }

        // Validates each segment for device names / alternate data streams and checks existing components for links.
        var current = validationStart;
        foreach (var segment in validationRelative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            ValidateSegment(segment, raw);
            current = Path.Combine(current, segment);

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                break; // Remaining segments do not exist; the lexical path is still inside the allowed boundary.
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new WorkspaceAccessException(
                    $"Access denied: '{raw}' traverses a symbolic link, junction, or other reparse point, which is not followed.");
            }
        }

        return combined;
    }

    private static void ValidateSegment(string segment, string raw)
    {
        if (segment is "." or "..")
        {
            // Path.GetFullPath already collapsed these; anything left cannot be trusted.
            throw new WorkspaceAccessException($"Access denied: '{raw}' contains an unresolved relative segment.");
        }

        var invalid = Path.GetInvalidFileNameChars();
        if (segment.IndexOfAny(invalid) >= 0)
        {
            throw new WorkspaceAccessException($"The path '{raw}' contains characters that are not allowed in file names.");
        }

        var stem = segment;
        var dot = stem.IndexOf('.');
        if (dot >= 0)
        {
            stem = stem[..dot];
        }

        if (ReservedDeviceNames.Contains(stem.TrimEnd(' ')))
        {
            throw new WorkspaceAccessException($"Access denied: '{raw}' uses the reserved device name '{stem}'.");
        }
    }
}
