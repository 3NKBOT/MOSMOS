using System.Globalization;
using System.Text;
using MOSMOS.Models;

namespace MOSMOS.Tools.Execution;

/// <summary>Stores full process output in the workspace when a tool's returned preview is truncated.</summary>
internal static class ToolOutputLog
{
    private const int MaxRetainedLogs = 20;

    public static string? CreatePath(string workspaceRoot, string toolName)
    {
        try
        {
            var directory = Path.Combine(workspaceRoot, ".mosmos", "tool-output");
            Directory.CreateDirectory(directory);
            Prune(directory);
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            return Path.Combine(directory, $"{toolName}-{stamp}.log");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static void AppendTruncationNotice(StringBuilder output, ProcessExecutionResult result, string workspaceRoot)
    {
        if (!result.OutputTruncated)
        {
            return;
        }

        output.AppendLine("[Output truncated]");
        var relative = ToWorkspaceRelative(workspaceRoot, result.FullOutputLogPath);
        if (relative is not null)
        {
            output.AppendLine($"Full output saved to: {relative}");
        }
    }

    private static string? ToWorkspaceRelative(string workspaceRoot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var fullRoot = Path.GetFullPath(workspaceRoot);
            var fullPath = Path.GetFullPath(path);
            return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                ? Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/')
                : fullPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    private static void Prune(string directory)
    {
        var files = new DirectoryInfo(directory).GetFiles("*.log");
        if (files.Length < MaxRetainedLogs)
        {
            return;
        }

        foreach (var file in files.OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaxRetainedLogs - 1))
        {
            try
            {
                file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort log retention: a locked or read-only old log must not break the current run.
            }
        }
    }
}
