using MOSMOS.Core.Agents;
using Xunit;

namespace MOSMOS.Tests.Core;

public sealed class SessionEventLogTests
{
    [Fact]
    public async Task AppendAndReadAll_RoundTripsEventsInOrder()
    {
        using var dir = new TempDirectory();
        var logPath = Path.Combine(dir.Path, "session-1.jsonl");
        var log = new SessionEventLog(logPath);

        await log.AppendAsync(new SessionLogEvent
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            SessionId = "s1",
            Kind = "session_started",
            Detail = "workspace=C:\\repo",
        });
        await log.AppendAsync(new SessionLogEvent
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            SessionId = "s1",
            Kind = "tool_executed",
            Detail = "read_file",
        });

        var events = await log.ReadAllAsync();

        Assert.Equal(2, events.Count);
        Assert.Equal("session_started", events[0].Kind);
        Assert.Equal("tool_executed", events[1].Kind);
        Assert.Equal("read_file", events[1].Detail);
    }
}
