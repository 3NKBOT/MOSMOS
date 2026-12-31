using System.Text.Json;

namespace MOSMOS.Core.Agents;

/// <summary>
/// A single immutable event in an append-only JSONL session log.
/// </summary>
public sealed record SessionLogEvent
{
    public required DateTimeOffset TimestampUtc { get; init; }
    public required string SessionId { get; init; }
    public required string Kind { get; init; }
    public string? Detail { get; init; }
}

/// <summary>
/// Append-only JSONL event-sourced session log stored per session.
/// </summary>
public sealed class SessionEventLog
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SessionEventLog(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    public async Task AppendAsync(SessionLogEvent entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var line = JsonSerializer.Serialize(entry) + Environment.NewLine;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.AppendAllTextAsync(_filePath, line, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SessionLogEvent>> ReadAllAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_filePath))
        {
            return [];
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var lines = await File.ReadAllLinesAsync(_filePath, cancellationToken).ConfigureAwait(false);
            var events = new List<SessionLogEvent>(lines.Length);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var parsed = JsonSerializer.Deserialize<SessionLogEvent>(line);
                if (parsed is not null)
                {
                    events.Add(parsed);
                }
            }

            return events;
        }
        finally
        {
            _gate.Release();
        }
    }
}
