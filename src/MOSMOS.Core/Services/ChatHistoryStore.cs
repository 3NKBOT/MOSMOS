using System.IO;
using System.Text.Json;

namespace MOSMOS.Core.Services;

public sealed record ChatHistoryMessage(string Role, string Content, string Footer, bool IsError)
{
    public string? WorkSummary { get; init; }

    /// <summary>Change journal ids for an assistant turn so diff review and undo survive a restart.</summary>
    public IReadOnlyList<string>? ChangeIds { get; init; }

    /// <summary>Full prompt text (including attached file contents) for a user turn, used when retrying.</summary>
    public string? ContextContent { get; init; }

    /// <summary>Workspace-relative attachment paths for a user turn so chips and edit attachments survive a restart.</summary>
    public IReadOnlyList<string>? IncludedFiles { get; init; }

    /// <summary>True when a user turn was sent in read-only plan mode.</summary>
    public bool PlanMode { get; init; }
}

public sealed record ChatHistoryConversation(
    string Id,
    string Title,
    DateTimeOffset UpdatedAt,
    string? WorkspacePath,
    IReadOnlyList<ChatHistoryMessage> Messages)
{
    /// <summary>Archived chats stay in history but are hidden from the active project lists.</summary>
    public bool IsArchived { get; init; }
}

public sealed record ChatHistorySummary(string Id, string Title, string Preview, string UpdatedLabel)
{
    public bool IsArchived { get; init; }

    public string? WorkspacePath { get; init; }
}

/// <summary>
/// Persists per-user chat history and the list of known project folders under the MOSMOS application-data root.
/// Deleting a conversation or a project's chats only rewrites these JSON files; workspace files are never touched.
/// </summary>
public sealed class ChatHistoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly string _projectsPath;
    private readonly string _archivedProjectsPath;
    private readonly object _lock = new();

    public ChatHistoryStore(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("A root directory is required.", nameof(rootDirectory));
        }

        var root = Path.GetFullPath(rootDirectory);
        _filePath = Path.Combine(root, "chat-history.json");
        _projectsPath = Path.Combine(root, "projects.json");
        _archivedProjectsPath = Path.Combine(root, "archived-projects.json");
    }

    public IReadOnlyList<string> LoadProjects()
    {
        lock (_lock)
        {
            return File.Exists(_projectsPath)
                ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_projectsPath), JsonOptions) ?? []
                : [];
        }
    }

    public void SaveProjects(IEnumerable<string> paths)
    {
        lock (_lock)
        {
            SaveFile(_projectsPath, paths);
        }
    }

    public IReadOnlyList<string> LoadArchivedProjects()
    {
        lock (_lock)
        {
            return File.Exists(_archivedProjectsPath)
                ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_archivedProjectsPath), JsonOptions) ?? []
                : [];
        }
    }

    public void SaveArchivedProjects(IEnumerable<string> paths)
    {
        lock (_lock)
        {
            SaveFile(_archivedProjectsPath, paths);
        }
    }

    public IReadOnlyList<ChatHistoryConversation> Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_filePath))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<ChatHistoryConversation>>(File.ReadAllText(_filePath), JsonOptions) ?? [];
            }
            catch (JsonException)
            {
                var backup = _filePath + ".corrupt-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");
                File.Copy(_filePath, backup, overwrite: false);
                return [];
            }
        }
    }

    public void Save(IEnumerable<ChatHistoryConversation> conversations)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        lock (_lock)
        {
            SaveFile(_filePath, conversations);
        }
    }

    /// <summary>Removes one conversation from the history file. Returns true when a conversation was removed.</summary>
    public bool DeleteConversation(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        lock (_lock)
        {
            var conversations = Load().ToList();
            var removed = conversations.RemoveAll(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (removed == 0)
            {
                return false;
            }

            Save(conversations);
            return true;
        }
    }

    /// <summary>Marks or clears the archived flag on one conversation. Returns true when the conversation exists.</summary>
    public bool SetArchived(string id, bool archived)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        lock (_lock)
        {
            var conversations = Load().ToList();
            var index = conversations.FindIndex(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (index < 0)
            {
                return false;
            }

            if (conversations[index].IsArchived != archived)
            {
                conversations[index] = conversations[index] with { IsArchived = archived };
                Save(conversations);
            }

            return true;
        }
    }

    /// <summary>Marks or clears the archived flag on every conversation under a project path.</summary>
    public int SetArchivedForProject(string? workspacePath, bool archived)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            return 0;
        }

        lock (_lock)
        {
            var conversations = Load().ToList();
            var changed = 0;
            for (var index = 0; index < conversations.Count; index++)
            {
                var item = conversations[index];
                if (!string.Equals(item.WorkspacePath, workspacePath, StringComparison.OrdinalIgnoreCase)
                    || item.IsArchived == archived)
                {
                    continue;
                }

                conversations[index] = item with { IsArchived = archived };
                changed++;
            }

            if (changed > 0)
            {
                Save(conversations);
            }

            return changed;
        }
    }

    /// <summary>
    /// Removes every conversation grouped under the given project folder path (case-insensitive) and returns how
    /// many were removed. A null or empty path removes nothing.
    /// </summary>
    public int DeleteConversationsForProject(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            return 0;
        }

        lock (_lock)
        {
            var conversations = Load().ToList();
            var removed = conversations.RemoveAll(item => string.Equals(item.WorkspacePath, workspacePath, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                Save(conversations);
            }

            return removed;
        }
    }

    private static void SaveFile<T>(string filePath, IEnumerable<T> items)
    {
        var directory = Path.GetDirectoryName(filePath)
            ?? throw new InvalidOperationException("The chat history path has no parent directory.");
        Directory.CreateDirectory(directory);

        var temporaryPath = filePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(items, JsonOptions));
            File.Move(temporaryPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
