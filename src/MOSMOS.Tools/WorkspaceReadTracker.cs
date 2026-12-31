using System.Collections.Concurrent;

namespace MOSMOS.Tools;

/// <summary>
/// Remembers the content hash each agent task observed (or last wrote) for a file. Modifying tools compare the current
/// file hash with this baseline so an external change made after the agent read the file becomes a conflict instead of
/// a silent overwrite.
/// </summary>
public sealed class WorkspaceReadTracker
{
    private readonly ConcurrentDictionary<string, string> _hashes = new(StringComparer.OrdinalIgnoreCase);

    public void RecordRead(string? taskId, string fullPath, string contentSha256)
    {
        _hashes[Key(taskId, fullPath)] = contentSha256;
    }

    public bool TryGetBaseline(string? taskId, string fullPath, out string contentSha256) =>
        _hashes.TryGetValue(Key(taskId, fullPath), out contentSha256!);

    public void Forget(string? taskId, string fullPath) => _hashes.TryRemove(Key(taskId, fullPath), out _);

    public void ClearTask(string? taskId)
    {
        var prefix = NormalizeTask(taskId) + "|";
        foreach (var key in _hashes.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _hashes.TryRemove(key, out _);
        }
    }

    private static string Key(string? taskId, string fullPath) => NormalizeTask(taskId) + "|" + NormalizePath(fullPath);

    private static string NormalizeTask(string? taskId) => string.IsNullOrWhiteSpace(taskId) ? "(default)" : taskId.Trim();

    private static string NormalizePath(string fullPath)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return fullPath;
        }
    }
}
