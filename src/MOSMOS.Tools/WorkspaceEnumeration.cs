namespace MOSMOS.Tools;

/// <summary>Shared, cancellation-aware directory enumeration that never follows links or noise folders by default.</summary>
internal static class WorkspaceEnumeration
{
    public const long MaximumTextFileBytes = 1_048_576;

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", ".vs", ".idea",
        "node_modules", "bin", "obj", "__pycache__", ".venv", "venv",
        ".pytest_cache", ".mypy_cache", ".gradle", "dist", "build", "target",
        ".next", ".nuxt", "vendor", "packages",
    };

    public static bool IsIgnoredDirectory(string name, bool includeIgnored) =>
        !includeIgnored && IgnoredDirectoryNames.Contains(name);

    public static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            attributes = default;
            return false;
        }
    }

    public static List<string> EnumerateDirectories(string directory, bool includeIgnored, ref int skipped)
    {
        var result = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateDirectories(directory))
            {
                if (IsIgnoredDirectory(Path.GetFileName(path), includeIgnored))
                {
                    continue;
                }

                if (!TryGetAttributes(path, out var attributes) || (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skipped++;
                    continue;
                }

                result.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            skipped++;
        }

        result.Sort(CompareFileNames);
        return result;
    }

    public static List<string> EnumerateFiles(string directory, ref int skipped)
    {
        var result = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                if (!TryGetAttributes(path, out var attributes) || (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skipped++;
                    continue;
                }

                result.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            skipped++;
        }

        result.Sort(CompareFileNames);
        return result;
    }

    public static string ToRelative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>Returns true when the first 4 KB of the file contain a NUL byte.</summary>
    public static async Task<bool> IsBinaryAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[4096];
        var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
        return buffer.AsSpan(0, read).IndexOf((byte)0) >= 0;
    }

    private static int CompareFileNames(string? left, string? right) =>
        string.Compare(Path.GetFileName(left), Path.GetFileName(right), StringComparison.OrdinalIgnoreCase);
}
