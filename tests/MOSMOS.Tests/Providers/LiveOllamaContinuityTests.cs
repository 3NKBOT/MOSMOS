using MOSMOS.Context;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Memory;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Providers;

public sealed class LiveOllamaFactAttribute : FactAttribute
{
    public LiveOllamaFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MOSMOS_LIVE_OLLAMA") != "1")
            Skip = "Set MOSMOS_LIVE_OLLAMA=1 to run against the local Ollama instance.";
    }
}

public sealed class LiveOllamaContinuityTests
{
    [LiveOllamaFact]
    public async Task LocalExplorerReadsWorkspaceFile()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("Demo.cs"), "public class Demo { public const string Code = \"CopperFinch\"; }");
        var provider = new OllamaChatProvider(new LocalHttpClientFactory(), NullLogger<OllamaChatProvider>.Instance);
        var coordinator = new ReadOnlySubagentCoordinator(new LocalChatService(provider), host.Dispatcher, NullLoggerFactory.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var results = await coordinator.RunAsync(
            [new SubagentAssignment("explorer", "Use read_file to inspect Demo.cs and report the value of Code.")],
            new ToolExecutionContext { WorkspaceRoot = host.WorkspaceRoot, ProviderId = "local", ModelId = "qwen3.5:4b" },
            1, timeout.Token);
        var result = Assert.Single(results);
        Assert.True(result.Succeeded, result.Summary);
        Assert.Contains("CopperFinch", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [LiveOllamaFact]
    public async Task ResumedPlanAndProjectFactReachLocalModel()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "project");
        var storage = Path.Combine(temp.Path, "memory");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "Playlist.cs"), "public class Playlist { }");
        var initial = new ProjectContextService(new JsonProjectMemoryStore(storage), new WorkspaceCodeIndex(),
            NullLogger<ProjectContextService>.Instance);
        await initial.StartAsync(root, "chat", "Inspect Playlist and report its codename", default);
        await initial.RememberAsync(root, "codename", "The project codename is CopperFinch.", default);
        await initial.FinishAsync(root, "chat", "interrupted", default);

        var reopened = new ProjectContextService(new JsonProjectMemoryStore(storage), new WorkspaceCodeIndex(),
            NullLogger<ProjectContextService>.Instance);
        var plan = await reopened.StartAsync(root, "chat", "continue", default);
        var reference = await reopened.BuildReferenceAsync(root, plan.Goal, default);
        var provider = new OllamaChatProvider(new LocalHttpClientFactory(), NullLogger<OllamaChatProvider>.Instance);
        var loop = new AgentExecutionLoop(new LocalChatService(provider), new NoTools(), new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var result = await agent.RunAsync(new AgentTask
        {
            UserRequest = "Continue. Return only the project codename from the project notes.",
            ProjectContext = $"Current task plan:\n{ProjectContextService.Format(plan)}\n{reference}",
            ProviderId = "local", ModelId = "qwen3.5:4b", Temperature = 0
        }, new AgentExecutionContext { TaskId = "live", WorkspaceRoot = root, MaxIterations = 3 });
        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("CopperFinch", result.FinalResponse ?? "", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class LocalHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client = new() { Timeout = Timeout.InfiniteTimeSpan };
        public HttpClient CreateClient(string name) => _client;
    }

    private sealed class LocalChatService(OllamaChatProvider provider) : IChatService
    {
        public IAsyncEnumerable<ChatStreamEvent> StreamAsync(string providerId, ChatRequest request, CancellationToken cancellationToken = default) =>
            provider.StreamChatAsync(new ProviderConfiguration
            {
                Id = "local", DisplayName = "Ollama", Kind = ProviderKind.Ollama,
                BaseUrl = "http://localhost:11434", TimeoutSeconds = 300
            }, request, cancellationToken);
    }

    private sealed class NoTools : IToolDispatcher
    {
        public IReadOnlyList<ToolDefinition> GetTools() => [];
        public ToolCallValidation Validate(ToolCall call) => ToolCallValidation.Invalid("unavailable", "No tools.");
        public Task<ToolResult> DispatchAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(ToolResult.Fail("unavailable", "No tools."));
    }
}
