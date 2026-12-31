using MOSMOS.Core.Abstractions;

namespace MOSMOS.Tools.Changes;

/// <summary>Single source of truth for where per-workspace MOSMOS editing data is stored.</summary>
internal static class WorkspaceDataLayout
{
    public static string NormalizeRoot(string workspaceRoot) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));

    public static string GetWorkspaceDirectory(IApplicationDataPaths paths, string workspaceRoot)
    {
        var normalized = NormalizeRoot(workspaceRoot);
        var hash = FileHashes.Sha256OfText(normalized.ToLowerInvariant())[..24];
        return Path.Combine(paths.RootDirectory, "workspaces", hash);
    }
}
