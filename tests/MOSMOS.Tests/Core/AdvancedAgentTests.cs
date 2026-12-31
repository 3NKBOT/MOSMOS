using MOSMOS.Core.Agents;
using MOSMOS.Core.Mcp;
using MOSMOS.Models;
using MOSMOS.Tests.Tools;

namespace MOSMOS.Tests.Core;

public sealed class AdvancedAgentTests
{
    [Fact]
    public void RuleBasedModelRouter_RoutesByTaskKindAndFallsBackToDefault()
    {
        var router = new RuleBasedModelRouter();
        var models = new List<ModelDescriptor>
        {
            new("p1", "Ollama", "llama3-8b-mini", "Mini"),
            new("p1", "Ollama", "qwen2.5-coder", "Coder"),
        };

        var quick = router.Route(new ModelRoutingRequest
        {
            TaskKind = AgentTaskKind.QuickLookup,
            AvailableModels = models,
            DefaultProviderId = "p1",
            DefaultModelId = "default-model",
        });
        Assert.Equal("llama3-8b-mini", quick.ModelId);

        var coding = router.Route(new ModelRoutingRequest
        {
            TaskKind = AgentTaskKind.Coding,
            AvailableModels = models,
            DefaultProviderId = "p1",
            DefaultModelId = "default-model",
        });
        Assert.Equal("qwen2.5-coder", coding.ModelId);

        var general = router.Route(new ModelRoutingRequest
        {
            TaskKind = AgentTaskKind.General,
            AvailableModels = models,
            DefaultProviderId = "p1",
            DefaultModelId = "default-model",
        });
        Assert.Equal("default-model", general.ModelId);
    }

    [Fact]
    public async Task ParallelAgentRunner_ExecutesTasksAndPreservesOrder()
    {
        using var dir = new TempDirectory();
        var runner = new ParallelAgentRunner(new FakeAgent());

        var items = new List<ParallelAgentWorkItem>
        {
            new(
                new AgentTask { TaskId = "t1", UserRequest = "first", ProviderId = "p", ModelId = "m" },
                new AgentExecutionContext { TaskId = "t1", WorkspaceRoot = dir.Path }),
            new(
                new AgentTask { TaskId = "t2", UserRequest = "second", ProviderId = "p", ModelId = "m" },
                new AgentExecutionContext { TaskId = "t2", WorkspaceRoot = dir.Path }),
        };

        var results = await runner.RunAllAsync(items, maxConcurrency: 2);

        Assert.Equal(2, results.Count);
        Assert.Equal("done:first", results[0].FinalResponse);
        Assert.Equal("done:second", results[1].FinalResponse);
    }

    [Fact]
    public async Task McpToolBridge_ListsAndInvokesMcpTools()
    {
        var bridge = new McpToolBridge(new FakeMcpClient());

        var defs = await bridge.GetToolDefinitionsAsync();
        Assert.Single(defs);
        Assert.Equal("mcp_echo", defs[0].Name);

        var result = await bridge.InvokeAsync(new ToolCall("1", "mcp_echo", """{"text":"hi"}"""));
        Assert.True(result.Success);
        Assert.Equal("""echo:{"text":"hi"}""", result.Content);
    }

    private sealed class FakeAgent : IAgent
    {
        public Task<AgentRunResult> RunAsync(
            AgentTask task,
            AgentExecutionContext context,
            IProgress<AgentEvent>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(AgentRunResult.Completed(task.TaskId, $"done:{task.UserRequest}", 1, 0));
    }

    private sealed class FakeMcpClient : IMcpClient
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<McpToolDescriptor>>([
                new McpToolDescriptor("mcp_echo", "Echoes input", "{}"),
            ]);

        public Task<ToolResult> CallToolAsync(string toolName, string argumentsJson, CancellationToken cancellationToken = default) =>
            Task.FromResult(ToolResult.Ok($"echo:{argumentsJson}", "ok"));
    }
}
