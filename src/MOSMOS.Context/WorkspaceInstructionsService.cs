using System.Text;

namespace MOSMOS.Context;

public sealed record WorkspaceInstructionFile(string RelativePath, string Content, bool Truncated);

public sealed record WorkspaceInstructions(
    IReadOnlyList<WorkspaceInstructionFile> Files,
    IReadOnlyList<string> Skipped)
{
    public bool HasInstructions => Files.Count > 0;
}

/// <summary>
/// Loads repository guidance files (AGENTS.md, or CLAUDE.md as a fallback) from the workspace root and shallow
/// subdirectories, enforcing depth, count, per-file size, and total size limits without following links.
/// </summary>
public sealed class WorkspaceInstructionsService
{
    public const int MaxSearchDepth = 4;
    public const int MaxFiles = 12;
    public const int MaxFileBytes = 32 * 1024;
    public const int MaxTotalCharacters = 96 * 1024;

    private static readonly string[] FileNames = ["AGENTS.md", "CLAUDE.md"];

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".vs", "dist", "build", "target", "packages", ".mosmos",
    };

    public async Task<WorkspaceInstructions> LoadAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return new WorkspaceInstructions([], []);
        }

        var rootFull = Path.GetFullPath(workspaceRoot);
        var files = new List<WorkspaceInstructionFile>();
        var skipped = new List<string>();
        var remaining = MaxTotalCharacters;

        foreach (var directory in EnumerateDirectories(rootFull))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (files.Count >= MaxFiles)
            {
                skipped.Add($"limit of {MaxFiles} instruction files reached");
                break;
            }

            var path = FindInstructionFile(directory);
            if (path is null)
            {
                continue;
            }

            var relative = Path.GetRelativePath(rootFull, path).Replace('\\', '/');
            if (!IsInsideRoot(rootFull, path))
            {
                skipped.Add($"{relative} (outside workspace)");
                continue;
            }

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{relative} (unreadable)");
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                skipped.Add($"{relative} (symbolic link)");
                continue;
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                continue;
            }

            if (info.Length > MaxFileBytes)
            {
                skipped.Add($"{relative} (larger than {MaxFileBytes / 1024} KB)");
                continue;
            }

            string content;
            try
            {
                content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{relative} (unreadable)");
                continue;
            }

            if (content.Contains('\0'))
            {
                skipped.Add($"{relative} (binary)");
                continue;
            }

            content = content.TrimStart('\uFEFF').Trim();
            if (content.Length == 0)
            {
                continue;
            }

            if (remaining <= 0)
            {
                skipped.Add($"{relative} (total instruction size limit reached)");
                continue;
            }

            var truncated = false;
            if (content.Length > remaining)
            {
                content = content[..remaining];
                truncated = true;
            }

            remaining -= content.Length;
            files.Add(new WorkspaceInstructionFile(relative, content, truncated));
        }

        return new WorkspaceInstructions(files, skipped);
    }

    public static string Format(WorkspaceInstructions instructions)
    {
        ArgumentNullException.ThrowIfNull(instructions);
        if (instructions.Files.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var file in instructions.Files)
        {
            builder.Append("<repository_instructions path=\"")
                .Append(file.RelativePath.Replace("\"", "&quot;", StringComparison.Ordinal))
                .AppendLine("\">");
            builder.AppendLine(file.Content);
            if (file.Truncated)
            {
                builder.AppendLine("[truncated]");
            }

            builder.AppendLine("</repository_instructions>");
        }

        return builder.ToString().TrimEnd();
    }

    private static string? FindInstructionFile(string directory)
    {
        foreach (var name in FileNames)
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static bool IsInsideRoot(string rootFull, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rootWithSeparator = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        return path.StartsWith(rootWithSeparator, comparison);
    }

    private static IEnumerable<string> EnumerateDirectories(string root)
    {
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            var (directory, depth) = queue.Dequeue();
            yield return directory;

            if (depth >= MaxSearchDepth)
            {
                continue;
            }

            string[] children;
            try
            {
                children = Directory.GetDirectories(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(children, StringComparer.OrdinalIgnoreCase);
            foreach (var child in children)
            {
                if (IgnoredDirectories.Contains(Path.GetFileName(child)))
                {
                    continue;
                }

                try
                {
                    var attributes = File.GetAttributes(child);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                queue.Enqueue((child, depth + 1));
            }
        }
    }
}
