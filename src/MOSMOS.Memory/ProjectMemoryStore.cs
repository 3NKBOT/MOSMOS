using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MOSMOS.Memory;

public sealed record ProjectMemoryEntry
{
    public required string Id { get; init; }
    public required string Category { get; init; }
    public required string Key { get; init; }
    public required string Content { get; init; }
    public bool Pinned { get; init; }
    public bool Ignored { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public interface IProjectMemoryStore
{
    Task<ProjectMemoryEntry> RememberAsync(
        string workspaceRoot,
        string category,
        string key,
        string content,
        CancellationToken cancellationToken = default);

    Task<ProjectMemoryEntry> SaveAsync(
        string workspaceRoot,
        string category,
        string key,
        string content,
        bool pinned,
        bool ignored,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProjectMemoryEntry>> RecallAsync(
        string workspaceRoot,
        string? query = null,
        string? category = null,
        int maxResults = 20,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProjectMemoryEntry>> ListAsync(
        string workspaceRoot,
        string? category = null,
        int maxResults = 200,
        CancellationToken cancellationToken = default);

    Task<bool> SetFlagsAsync(
        string workspaceRoot,
        string category,
        string key,
        bool pinned,
        bool ignored,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveAsync(
        string workspaceRoot,
        string category,
        string key,
        CancellationToken cancellationToken = default);

    Task<bool> ForgetAsync(
        string workspaceRoot,
        string key,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Persists long-term project facts, conventions, and architectural decisions per workspace.
/// </summary>
public sealed class JsonProjectMemoryStore : IProjectMemoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _memoryDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonProjectMemoryStore(string? memoryDirectory = null)
    {
        _memoryDirectory = memoryDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MOSMOS",
            "memory");
    }

    public async Task<ProjectMemoryEntry> RememberAsync(
        string workspaceRoot,
        string category,
        string key,
        string content,
        CancellationToken cancellationToken = default)
    {
        return await SaveCoreAsync(workspaceRoot, category, key, content, pinned: null, ignored: null, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ProjectMemoryEntry> SaveAsync(
        string workspaceRoot,
        string category,
        string key,
        string content,
        bool pinned,
        bool ignored,
        CancellationToken cancellationToken = default)
    {
        return await SaveCoreAsync(workspaceRoot, category, key, content, pinned, ignored, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ProjectMemoryEntry> SaveCoreAsync(
        string workspaceRoot,
        string category,
        string key,
        string content,
        bool? pinned,
        bool? ignored,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        var normalizedCategory = string.IsNullOrWhiteSpace(category) ? "fact" : category.Trim().ToLowerInvariant();
        var normalizedKey = key.Trim();
        var now = DateTimeOffset.UtcNow;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await LoadEntriesAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
            var existingIndex = entries.FindIndex(e =>
                string.Equals(e.Key, normalizedKey, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Category, normalizedCategory, StringComparison.OrdinalIgnoreCase));

            ProjectMemoryEntry saved;
            if (existingIndex >= 0)
            {
                var existing = entries[existingIndex];
                saved = existing with
                {
                    Content = content.Trim(),
                    Pinned = pinned ?? existing.Pinned,
                    Ignored = ignored ?? existing.Ignored,
                    UpdatedAtUtc = now,
                };
                entries[existingIndex] = saved;
            }
            else
            {
                saved = new ProjectMemoryEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Category = normalizedCategory,
                    Key = normalizedKey,
                    Content = content.Trim(),
                    Pinned = pinned ?? false,
                    Ignored = ignored ?? false,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                };
                entries.Add(saved);
            }

            await SaveEntriesAsync(workspaceRoot, entries, cancellationToken).ConfigureAwait(false);
            return saved;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ProjectMemoryEntry>> RecallAsync(
        string workspaceRoot,
        string? query = null,
        string? category = null,
        int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return [];
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await LoadEntriesAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
            IEnumerable<ProjectMemoryEntry> filtered = entries.Where(e => !e.Ignored);

            if (!string.IsNullOrWhiteSpace(category))
            {
                var cat = category.Trim();
                filtered = filtered.Where(e => string.Equals(e.Category, cat, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(query))
            {
                var terms = query.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                filtered = filtered
                    .Select(e => (Entry: e, Score: ScoreEntry(e, terms)))
                    .Where(x => x.Score > 0)
                    .OrderByDescending(x => x.Entry.Pinned)
                    .ThenByDescending(x => x.Score)
                    .ThenByDescending(x => x.Entry.UpdatedAtUtc)
                    .Select(x => x.Entry);
            }
            else
            {
                filtered = filtered
                    .OrderByDescending(e => e.Pinned)
                    .ThenByDescending(e => e.UpdatedAtUtc);
            }

            return filtered.Take(Math.Max(1, maxResults)).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ProjectMemoryEntry>> ListAsync(
        string workspaceRoot,
        string? category = null,
        int maxResults = 200,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return [];
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await LoadEntriesAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
            IEnumerable<ProjectMemoryEntry> filtered = entries;
            if (!string.IsNullOrWhiteSpace(category))
            {
                var cat = category.Trim();
                filtered = filtered.Where(e => string.Equals(e.Category, cat, StringComparison.OrdinalIgnoreCase));
            }

            return filtered
                .OrderByDescending(e => e.Pinned)
                .ThenBy(e => e.Ignored)
                .ThenByDescending(e => e.UpdatedAtUtc)
                .Take(Math.Max(1, maxResults))
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> SetFlagsAsync(
        string workspaceRoot,
        string category,
        string key,
        bool pinned,
        bool ignored,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var normalizedCategory = category.Trim().ToLowerInvariant();
        var normalizedKey = key.Trim();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await LoadEntriesAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
            var index = entries.FindIndex(e =>
                string.Equals(e.Key, normalizedKey, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Category, normalizedCategory, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return false;
            }

            var existing = entries[index];
            if (existing.Pinned == pinned && existing.Ignored == ignored)
            {
                return true;
            }

            entries[index] = existing with { Pinned = pinned, Ignored = ignored };
            await SaveEntriesAsync(workspaceRoot, entries, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RemoveAsync(
        string workspaceRoot,
        string category,
        string key,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var normalizedCategory = category.Trim().ToLowerInvariant();
        var normalizedKey = key.Trim();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await LoadEntriesAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
            var removed = entries.RemoveAll(e =>
                string.Equals(e.Key, normalizedKey, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Category, normalizedCategory, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                await SaveEntriesAsync(workspaceRoot, entries, cancellationToken).ConfigureAwait(false);
                return true;
            }
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ForgetAsync(
        string workspaceRoot,
        string key,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await LoadEntriesAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
            var removed = entries.RemoveAll(e => string.Equals(e.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                await SaveEntriesAsync(workspaceRoot, entries, cancellationToken).ConfigureAwait(false);
                return true;
            }
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static int ScoreEntry(ProjectMemoryEntry entry, string[] terms)
    {
        var score = 0;
        foreach (var term in terms)
        {
            if (entry.Key.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 3;
            }
            if (entry.Category.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
            }
            if (entry.Content.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 1;
            }
        }
        return score;
    }

    private string GetStorePath(string workspaceRoot)
    {
        var normalized = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
        return Path.Combine(_memoryDirectory, $"{hash}.json");
    }

    private async Task<List<ProjectMemoryEntry>> LoadEntriesAsync(string workspaceRoot, CancellationToken cancellationToken)
    {
        var path = GetStorePath(workspaceRoot);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<List<ProjectMemoryEntry>>(json, JsonOptions) ?? [];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // Never silently treat an unreadable store as empty: the next save would overwrite the
            // real file with just the delta and lose every existing entry. Preserve a backup first,
            // then fail loudly so callers can surface the problem. A missing file (handled above)
            // is the only case that legitimately loads as empty.
            string? backupPath = null;
            try
            {
                backupPath = path + ".corrupt-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
                File.Copy(path, backupPath, overwrite: false);
            }
            catch
            {
                backupPath = null;
            }

            throw new InvalidOperationException(
                $"Project memory at '{path}' could not be read and was left unchanged" +
                (backupPath is null ? "." : $"; a backup copy was saved to '{backupPath}'.") +
                $" Restore or delete that file to use project memory again. ({ex.Message})",
                ex);
        }
    }

    private async Task SaveEntriesAsync(string workspaceRoot, List<ProjectMemoryEntry> entries, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_memoryDirectory);
        var path = GetStorePath(workspaceRoot);
        var json = JsonSerializer.Serialize(entries, JsonOptions);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
                .ConfigureAwait(false);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                    // Best-effort cleanup of the abandoned temporary file.
                }
            }
        }
    }
}
