using Microsoft.Extensions.Logging.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Mcp;
using MOSMOS.Models;

namespace MOSMOS.Tests.Core;

public sealed class McpToolDispatcherTests
{
    [Fact]
    public async Task RefreshAsync_WhenDisabled_ClearsToolsWithoutContactingServer()
    {
        var inner = new RecordingDispatcher("read_file");
        var client = new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")]);
        var dispatcher = new McpToolDispatcher(inner, client, () => true, NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();
        Assert.True(dispatcher.HasMcpTools);

        var disabled = new FakeMcpClient([new McpToolDescriptor("mcp_other", "Other", "{}")]);
        var gated = new McpToolDispatcher(inner, disabled, () => false, NullLogger<McpToolDispatcher>.Instance);
        await gated.RefreshAsync();

        Assert.False(gated.HasMcpTools);
        Assert.Equal(0, disabled.ListCalls);
        Assert.Equal(["read_file"], gated.GetTools().Select(tool => tool.Name).ToArray());
    }

    [Fact]
    public async Task RefreshAsync_RejectsInvalidNamesDuplicatesAndLocalConflicts()
    {
        var inner = new RecordingDispatcher("read_file");
        var client = new FakeMcpClient(
        [
            new McpToolDescriptor("mcp_echo", "Echo", "{}"),
            new McpToolDescriptor("bad name!", "Invalid", "{}"),
            new McpToolDescriptor("read_file", "Conflicts with local tool", "{}"),
            new McpToolDescriptor("MCP_ECHO", "Case-insensitive duplicate", "{}"),
        ]);
        var dispatcher = new McpToolDispatcher(inner, client, () => true, NullLogger<McpToolDispatcher>.Instance);

        await dispatcher.RefreshAsync();

        Assert.True(dispatcher.HasMcpTools);
        Assert.Equal(["read_file", "mcp_echo"], dispatcher.GetTools().Select(tool => tool.Name).ToArray());
    }

    [Fact]
    public async Task RefreshAsync_WhenServerFails_KeepsLocalToolsOnly()
    {
        var inner = new RecordingDispatcher("read_file");
        var client = new FakeMcpClient([]) { ListError = new InvalidOperationException("server offline") };
        var dispatcher = new McpToolDispatcher(inner, client, () => true, NullLogger<McpToolDispatcher>.Instance);

        await dispatcher.RefreshAsync();

        Assert.False(dispatcher.HasMcpTools);
        Assert.Equal(["read_file"], dispatcher.GetTools().Select(tool => tool.Name).ToArray());
    }

    [Theory]
    [InlineData("[]", false)]
    [InlineData("{", false)]
    [InlineData("{}", true)]
    [InlineData("""{"text":"hi"}""", true)]
    public async Task Validate_McpTool_RequiresJsonObjectArguments(string argumentsJson, bool expectedValid)
    {
        var dispatcher = await CreateEnabledDispatcherAsync();
        var call = new ToolCall("call-1", "mcp_echo", argumentsJson);

        var validation = dispatcher.Validate(call);

        Assert.Equal(expectedValid, validation.IsValid);
        if (!expectedValid)
        {
            Assert.Equal("invalid_arguments", validation.ErrorCode);
        }
    }

    [Fact]
    public async Task Validate_UnknownTool_DelegatesToInnerDispatcher()
    {
        var inner = new RecordingDispatcher("read_file");
        var dispatcher = new McpToolDispatcher(inner, new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")]),
            () => true, NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();

        dispatcher.Validate(new ToolCall("call-1", "read_file", "{}"));
        dispatcher.Validate(new ToolCall("call-2", "missing_tool", "{}"));

        Assert.Equal(["read_file", "missing_tool"], inner.ValidatedCalls);
    }

    [Fact]
    public async Task DispatchAsync_McpTool_RequiresApprovalHandler()
    {
        var inner = new RecordingDispatcher("read_file");
        var client = new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")]);
        var dispatcher = new McpToolDispatcher(inner, client, () => true, NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();

        var result = await dispatcher.DispatchAsync(
            new ToolCall("call-1", "mcp_echo", """{"text":"hi"}"""),
            new ToolExecutionContext { WorkspaceRoot = Path.GetTempPath() });

        Assert.False(result.Success);
        Assert.Equal("approval_required", result.ErrorCode);
        Assert.Equal(0, client.CallCount);
        Assert.True(dispatcher.Validate(new ToolCall("call-1", "mcp_echo", "{}")).IsValid);
    }

    [Fact]
    public async Task DispatchAsync_McpTool_DeniedApprovalIsReportedAndNeverInvokesClient()
    {
        var inner = new RecordingDispatcher("read_file");
        var client = new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")]);
        var dispatcher = new McpToolDispatcher(inner, client, () => true, NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();
        ToolApprovalRequest? captured = null;

        var result = await dispatcher.DispatchAsync(
            new ToolCall("call-1", "mcp_echo", """{"text":"hi"}"""),
            new ToolExecutionContext
            {
                WorkspaceRoot = Path.GetTempPath(),
                ApprovalHandler = (request, _) =>
                {
                    captured = request;
                    return Task.FromResult(ToolApprovalDecision.Deny("not now"));
                },
            });

        Assert.False(result.Success);
        Assert.Equal("approval_denied", result.ErrorCode);
        Assert.Contains("not now", result.ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal(0, client.CallCount);
        Assert.NotNull(captured);
        Assert.Equal("mcp_echo", captured!.ToolName);
        Assert.Equal("MCP server", captured.Path);
        Assert.Contains("hi", captured.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DispatchAsync_McpTool_ApprovedCallInvokesClientAndReturnsResult()
    {
        var inner = new RecordingDispatcher("read_file");
        var client = new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")]);
        var dispatcher = new McpToolDispatcher(inner, client, () => true, NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();

        var result = await dispatcher.DispatchAsync(
            new ToolCall("call-1", "mcp_echo", """{"text":"hi"}"""),
            new ToolExecutionContext
            {
                WorkspaceRoot = Path.GetTempPath(),
                ApprovalHandler = (_, _) => Task.FromResult(ToolApprovalDecision.Allow),
            });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("""echo:{"text":"hi"}""", result.Content);
        Assert.Equal(1, client.CallCount);
        Assert.Equal("mcp_echo", client.LastToolName);
        Assert.Empty(inner.DispatchedCalls);
    }

    [Fact]
    public async Task DispatchAsync_McpTool_PolicyAllowsExplicitRuleWithoutApprovalHandler()
    {
        var inner = new RecordingDispatcher("read_file");
        var client = new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")]);
        var dispatcher = new McpToolDispatcher(inner, client, () => true, NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();

        var result = await dispatcher.DispatchAsync(
            new ToolCall("call-1", "mcp_echo", """{"text":"hi"}"""),
            new ToolExecutionContext
            {
                WorkspaceRoot = Path.GetTempPath(),
                PermissionPolicy = new ToolPermissionPolicy
                {
                    Rules = [new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "mcp_echo" }],
                },
            });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public async Task DispatchAsync_McpTool_PolicyRulesAndModesDenyBeforeApprovalOrClientCall()
    {
        var inner = new RecordingDispatcher("read_file");
        var client = new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")]);
        var dispatcher = new McpToolDispatcher(inner, client, () => true, NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();
        var approvals = 0;
        Task<ToolApprovalDecision> Allow(ToolApprovalRequest _, CancellationToken __)
        {
            approvals++;
            return Task.FromResult(ToolApprovalDecision.Allow);
        }

        var readOnly = await dispatcher.DispatchAsync(
            new ToolCall("call-1", "mcp_echo", "{}"),
            new ToolExecutionContext
            {
                WorkspaceRoot = Path.GetTempPath(),
                ApprovalHandler = Allow,
                PermissionPolicy = new ToolPermissionPolicy { ReadOnly = true },
            });
        var deniedByRule = await dispatcher.DispatchAsync(
            new ToolCall("call-2", "mcp_echo", "{}"),
            new ToolExecutionContext
            {
                WorkspaceRoot = Path.GetTempPath(),
                ApprovalHandler = Allow,
                PermissionPolicy = new ToolPermissionPolicy
                {
                    Rules = [new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "mcp_echo" }],
                },
            });
        var untrusted = await dispatcher.DispatchAsync(
            new ToolCall("call-3", "mcp_echo", "{}"),
            new ToolExecutionContext
            {
                WorkspaceRoot = Path.GetTempPath(),
                ApprovalHandler = Allow,
                PermissionPolicy = new ToolPermissionPolicy
                {
                    RequireTrustedWorkspace = true,
                    WorkspaceTrusted = false,
                },
            });

        Assert.Equal("read_only_restricted", readOnly.ErrorCode);
        Assert.Equal("permission_rule_denied", deniedByRule.ErrorCode);
        Assert.Equal("workspace_untrusted", untrusted.ErrorCode);
        Assert.Equal(0, approvals);
        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task DispatchAsync_McpTool_WhenClientThrows_ReturnsStructuredMcpError()
    {
        var inner = new RecordingDispatcher("read_file");
        var client = new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")])
        {
            CallError = new HttpRequestException("connection refused"),
        };
        var dispatcher = new McpToolDispatcher(inner, client, () => true, NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();

        var result = await dispatcher.DispatchAsync(
            new ToolCall("call-1", "mcp_echo", "{}"),
            new ToolExecutionContext
            {
                WorkspaceRoot = Path.GetTempPath(),
                ApprovalHandler = (_, _) => Task.FromResult(ToolApprovalDecision.Allow),
            });

        Assert.False(result.Success);
        Assert.Equal("mcp_error", result.ErrorCode);
        Assert.Contains("connection refused", result.ErrorMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DispatchAsync_LocalTool_DelegatesToInnerDispatcher()
    {
        var inner = new RecordingDispatcher("read_file");
        var dispatcher = new McpToolDispatcher(inner, new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")]),
            () => true, NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();

        var result = await dispatcher.DispatchAsync(
            new ToolCall("call-1", "read_file", "{}"),
            new ToolExecutionContext { WorkspaceRoot = Path.GetTempPath() });

        Assert.True(result.Success);
        Assert.Equal("local:read_file", result.Content);
        Assert.Equal(["read_file"], inner.DispatchedCalls);
    }

    private static async Task<McpToolDispatcher> CreateEnabledDispatcherAsync()
    {
        var dispatcher = new McpToolDispatcher(
            new RecordingDispatcher("read_file"),
            new FakeMcpClient([new McpToolDescriptor("mcp_echo", "Echo", "{}")]),
            () => true,
            NullLogger<McpToolDispatcher>.Instance);
        await dispatcher.RefreshAsync();
        return dispatcher;
    }

    private sealed class RecordingDispatcher(params string[] toolNames) : IToolDispatcher
    {
        public List<string> ValidatedCalls { get; } = [];
        public List<string> DispatchedCalls { get; } = [];

        public IReadOnlyList<ToolDefinition> GetTools() => toolNames
            .Select(name => new ToolDefinition { Name = name, Description = name, ParametersSchemaJson = "{}" })
            .ToArray();

        public ToolCallValidation Validate(ToolCall call)
        {
            ValidatedCalls.Add(call.Name);
            return ToolCallValidation.Valid;
        }

        public Task<ToolResult> DispatchAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            DispatchedCalls.Add(call.Name);
            return Task.FromResult(ToolResult.Ok($"local:{call.Name}"));
        }
    }

    private sealed class FakeMcpClient(IReadOnlyList<McpToolDescriptor> tools) : IMcpClient
    {
        public int ListCalls { get; private set; }
        public int CallCount { get; private set; }
        public string? LastToolName { get; private set; }
        public Exception? ListError { get; init; }
        public Exception? CallError { get; init; }

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default)
        {
            ListCalls++;
            if (ListError is not null)
            {
                throw ListError;
            }

            return Task.FromResult(tools);
        }

        public Task<ToolResult> CallToolAsync(string toolName, string argumentsJson, CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastToolName = toolName;
            if (CallError is not null)
            {
                throw CallError;
            }

            return Task.FromResult(ToolResult.Ok($"echo:{argumentsJson}", "ok"));
        }
    }
}
