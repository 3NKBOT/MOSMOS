namespace MOSMOS.Core.Abstractions;

/// <summary>
/// Read access to unsaved editor buffers. Editing tools use this to stay consistent with what the user sees in the
/// embedded editor: the agent reads the buffer, and refuses to overwrite a file that has unsaved user edits.
/// </summary>
public interface IUnsavedBufferProvider
{
    bool TryGetUnsavedBuffer(string workspaceRoot, string fullPath, out string content);
}

/// <summary>In-memory registry shared between the desktop editor and the editing tools. Thread-safe.</summary>
public sealed class UnsavedBufferRegistry : IUnsavedBufferProvider
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _buffers = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string workspaceRoot, string fullPath, string content)
    {
        lock (_gate)
        {
            _buffers[Key(workspaceRoot, fullPath)] = content;
        }
    }

    public void Remove(string workspaceRoot, string fullPath)
    {
        lock (_gate)
        {
            _buffers.Remove(Key(workspaceRoot, fullPath));
        }
    }

    public void RemoveAll(string workspaceRoot)
    {
        var prefix = Normalize(workspaceRoot) + "|";
        lock (_gate)
        {
            foreach (var key in _buffers.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                _buffers.Remove(key);
            }
        }
    }

    public bool TryGetUnsavedBuffer(string workspaceRoot, string fullPath, out string content)
    {
        lock (_gate)
        {
            if (_buffers.TryGetValue(Key(workspaceRoot, fullPath), out var buffered))
            {
                content = buffered;
                return true;
            }
        }

        content = string.Empty;
        return false;
    }

    public bool HasUnsavedBuffer(string workspaceRoot, string fullPath)
    {
        lock (_gate)
        {
            return _buffers.ContainsKey(Key(workspaceRoot, fullPath));
        }
    }

    private static string Key(string workspaceRoot, string fullPath) => Normalize(workspaceRoot) + "|" + Normalize(fullPath);

    private static string Normalize(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return path.Trim();
        }
    }
}
