using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tools.DependencyInjection;
using MOSMOS.Tools;
using MOSMOS.Tools.Subagents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Core;

public sealed class ReadOnlySubagentTests
{
    [Fact]
    public async Task SettingsHideDelegationAndInvalidAssignmentsAreRejected()
    {
        var settings = new FakeSettingsService(new AppSettings());
        using var services = new ServiceCollection().BuildServiceProvider();
        var tool = new DelegateSubagentsTool(services, new RecordingChat(), settings, NullLoggerFactory.Instance);
        var registry = new ToolRegistry([tool], NullLogger<ToolRegistry>.Instance);
        Assert.Single(registry.GetTools());
        Assert.False(tool.ValidateArguments("""{"assignments":[{"role":"implementer","task":"Edit"}]}""").IsValid);
        Assert.False(tool.ValidateArguments("""{"assignments":[]}""").IsValid);
        await settings.SaveAsync(settings.Current with { SubagentsEnabled = false });
        Assert.Empty(registry.GetTools());
        Assert.False(registry.Validate(new ToolCall("d", "delegate_subagents", "{}")).IsValid);
    }

    [Fact]
    public async Task ParentDelegatesToChildAndReceivesFindingsAndProgress()
    {
        using var temp = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "Demo.cs"), "public class Demo { }");
        var chat = new ParentAndChildChat();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IChatService>(chat);
        services.AddSingleton<ISettingsService>(new FakeSettingsService(new AppSettings()));
        services.AddMOSMOSTools();
        services.AddMOSMOSSubagents();
        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IToolDispatcher>();
        var loop = new AgentExecutionLoop(chat, dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var progress = new EventCollector();
        var context = new AgentExecutionContext { TaskId = "parent", WorkspaceRoot = temp.Path };
        var result = await new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance).RunAsync(
            new AgentTask { UserRequest = "Main task", ProviderId = "p", ModelId = "m" }, context, progress);

        Assert.True(result.Succeeded, result.Error);
        var delegation = Assert.Single(context.ToolInvocations, r => r.ToolName == "delegate_subagents");
        Assert.Contains("Demo.cs", delegation.Result.Content);
        Assert.Contains(progress.Events, e => e.Kind == AgentEventKind.SubagentProgress && e.ToolCallId == "delegate");
        Assert.True(chat.ChildSawOnlyReadTools);
    }

    [Fact]
    public async Task ChildToolsExcludeEditsAndFurtherDelegation()
    {
        var inner = new RecordingDispatcher();
        var child = new ReadOnlyToolDispatcher(inner);
        Assert.Equal(["read_file"], child.GetTools().Select(t => t.Name));
        var edit = new ToolCall("edit", "write_file", "{}");
        Assert.False(child.Validate(edit).IsValid);
        var result = await child.DispatchAsync(edit, new ToolExecutionContext { WorkspaceRoot = "." });
        Assert.False(result.Success);
        Assert.False(child.Validate(new ToolCall("delegate", "delegate_subagents", "{}")).IsValid);
        Assert.Empty(inner.Calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AssignmentsHaveSeparateContextsAndRespectConcurrency(int concurrency)
    {
        using var temp = new TempDirectory();
        var chat = new RecordingChat();
        var events = new ConcurrentQueue<string>();
        var coordinator = new ReadOnlySubagentCoordinator(chat, new RecordingDispatcher(), NullLoggerFactory.Instance);
        var results = await coordinator.RunAsync([
            new("explorer", "Inspect Alpha"), new("reviewer", "Review Beta"), new("explorer", "Inspect Gamma")
        ], new ToolExecutionContext
        {
            WorkspaceRoot = temp.Path, ProviderId = "provider", ModelId = "model",
            ReportSubagentProgress = events.Enqueue
        }, concurrency, default);

        Assert.All(results, result => Assert.True(result.Succeeded, result.Summary));
        Assert.Equal(3, results.Count);
        Assert.InRange(chat.Peak, 1, concurrency);
        if (concurrency == 2) Assert.Equal(2, chat.Peak);
        Assert.Equal(3, chat.Requests.Count);
        Assert.All(chat.Requests, request => Assert.Single(request.Messages, m => m.Role == ChatRole.User));
        Assert.Contains(events, e => e.Contains("completed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancellationStopsDelegatedWork()
    {
        using var temp = new TempDirectory();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var coordinator = new ReadOnlySubagentCoordinator(new RecordingChat(), new RecordingDispatcher(), NullLoggerFactory.Instance);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.RunAsync(
            [new("explorer", "Inspect")],
            new ToolExecutionContext { WorkspaceRoot = temp.Path, ProviderId = "p", ModelId = "m" }, 1, cancelled.Token));
    }

    private sealed class RecordingDispatcher : IToolDispatcher
    {
        public List<string> Calls { get; } = [];
        public IReadOnlyList<ToolDefinition> GetTools() => new[] { "read_file", "write_file", "delegate_subagents" }
            .Select(name => new ToolDefinition { Name = name, Description = name, ParametersSchemaJson = "{}" }).ToArray();
        public ToolCallValidation Validate(ToolCall call) => ToolCallValidation.Valid;
        public Task<ToolResult> DispatchAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Calls.Add(call.Name);
            return Task.FromResult(ToolResult.Ok("read"));
        }
    }

    private sealed class RecordingChat : IChatService
    {
        private int _active;
        private int _peak;
        public int Peak => _peak;
        public ConcurrentBag<ChatRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(string providerId, ChatRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var active = Interlocked.Increment(ref _active);
            int previous;
            do { previous = _peak; }
            while (active > previous && Interlocked.CompareExchange(ref _peak, active, previous) != previous);
            try
            {
                await Task.Delay(100, cancellationToken);
                yield return ChatStreamEvent.Delta("Inspection complete.");
                yield return ChatStreamEvent.Completed();
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private sealed class EventCollector : IProgress<AgentEvent>
    {
        public ConcurrentQueue<AgentEvent> Events { get; } = new();
        public void Report(AgentEvent value) => Events.Enqueue(value);
    }

    private sealed class ParentAndChildChat : IChatService
    {
        public bool ChildSawOnlyReadTools { get; private set; }
        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(string providerId, ChatRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var child = request.Messages.Any(m => m.Role == ChatRole.User && m.Content == "Inspect Demo");
            var hasToolResult = request.Messages.Any(m => m.Role == ChatRole.Tool);
            if (child)
            {
                ChildSawOnlyReadTools = request.Tools is { Count: > 0 } &&
                    request.Tools.All(t => t.Name != "delegate_subagents" && t.Name != "create_file");
                if (!hasToolResult)
                    yield return ChatStreamEvent.ForToolCall(new ToolCall("read", "read_file", """{"path":"Demo.cs"}"""));
                else yield return ChatStreamEvent.Delta("Demo.cs declares Demo.");
            }
            else if (!hasToolResult)
                yield return ChatStreamEvent.ForToolCall(new ToolCall("delegate", "delegate_subagents",
                    """{"assignments":[{"role":"explorer","task":"Inspect Demo"}]}"""));
            else yield return ChatStreamEvent.Delta("Demo was inspected.");
            yield return ChatStreamEvent.Completed();
        }
    }
}
