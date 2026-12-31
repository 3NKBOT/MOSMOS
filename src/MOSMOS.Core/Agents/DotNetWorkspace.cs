using System.Security;

namespace MOSMOS.Core.Agents;

/// <summary>
/// Discovers the .NET solution and project files that build_project, run_tests, automatic verification, and the agent
/// prompt can target. Shared by the loop, the planner, and the verification pass so they agree on whether the workspace
/// is a .NET workspace.
/// </summary>
public static class DotNetWorkspace
{
    public const int MaxSearchDepth = 2;

    private static readonly string[] SolutionExtensions = [".sln", ".slnx"];

    private static readonly string[] ProjectExtensions = [".csproj"];

    private static readonly string[] AllExtensions = [.. SolutionExtensions, .. ProjectExtensions];

    private static readonly string[] SourceOrProjectExtensions =
    [
        ".cs", ".csx", ".csproj", ".fs", ".fsproj", ".fsx", ".vb", ".vbproj",
        ".sln", ".slnx", ".props", ".targets", ".razor", ".cshtml", ".resx", ".xaml",
    ];

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".vs", "dist", "build", "target", "packages", ".mosmos",
    };

    /// <summary>True when the workspace contains any .sln, .slnx, or .csproj within two folders of the root.</summary>
    public static bool HasDotNetProject(string workspaceRoot) => FindBuildTargets(workspaceRoot).Count > 0;

    /// <summary>
    /// Returns the preferred build and test targets: solutions when any exist, otherwise projects. Paths are relative to
    /// the workspace root and use forward slashes.
    /// </summary>
    public static IReadOnlyList<string> FindBuildTargets(string workspaceRoot)
    {
        var solutions = FindFiles(workspaceRoot, SolutionExtensions);
        return solutions.Count > 0 ? solutions : FindFiles(workspaceRoot, ProjectExtensions);
    }

    /// <summary>Returns the single .NET target when exactly one solution or project is available, otherwise null.</summary>
    public static string? FindUniqueTarget(string workspaceRoot)
    {
        var targets = FindBuildTargets(workspaceRoot);
        return targets.Count == 1 ? targets[0] : null;
    }

    /// <summary>
    /// True when the path names a .NET source, project, solution, or build file whose change should trigger .NET build
    /// and test verification. HTML, CSS, JavaScript, Markdown, and other static or non-.NET files return false.
    /// </summary>
    public static bool IsDotNetSourceOrProjectFile(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && SourceOrProjectExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the workspace root itself contains a .sln, .slnx, or .csproj file.</summary>
    public static bool HasRootTarget(string workspaceRoot)
    {
        try
        {
            if (!Directory.Exists(workspaceRoot))
            {
                return false;
            }

            return Directory.EnumerateFiles(workspaceRoot).Any(file =>
            {
                var extension = Path.GetExtension(file);
                return AllExtensions.Any(expected => extension.Equals(expected, StringComparison.OrdinalIgnoreCase));
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> FindFiles(string root, string[] extensions)
    {
        var results = new List<string>();
        if (!Directory.Exists(root))
        {
            return results;
        }

        var pending = new Queue<(string Directory, int Depth)>();
        pending.Enqueue((root, 0));

        while (pending.Count > 0)
        {
            var (directory, depth) = pending.Dequeue();
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    var extension = Path.GetExtension(file);
                    if (extensions.Any(expected => extension.Equals(expected, StringComparison.OrdinalIgnoreCase)))
                    {
                        results.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                continue;
            }

            if (depth >= MaxSearchDepth)
            {
                continue;
            }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    if (IgnoredDirectories.Contains(Path.GetFileName(child)))
                    {
                        continue;
                    }

                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    pending.Enqueue((child, depth + 1));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Best-effort workspace scan: unreadable or disappearing entries are skipped, not fatal.
            }
        }

        return results.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
