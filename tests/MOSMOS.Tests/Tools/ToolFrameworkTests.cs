using System.Text.Json;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Tools;

public sealed class ToolFrameworkTests
{
    [Fact]
    public void Registry_DiscoversAllFiveBuiltInToolsWithSchemas()
    {
        var registry = CreateRegistry();

        var tools = registry.GetTools();

        Assert.Equal(
            ["get_file_info", "get_project_structure", "list_files", "read_file", "search_files"],
            tools.Select(tool => tool.Name).ToArray());
        Assert.All(tools, tool =>
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            using var schema = JsonDocument.Parse(tool.ParametersSchemaJson);
            Assert.Equal(JsonValueKind.Object, schema.RootElement.ValueKind);
            Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
        });
    }

    [Fact]
    public void AddMOSMOSTools_RegistersAllToolsAndTheDispatcher()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMOSMOSTools();

        using var provider = services.BuildServiceProvider();

        var dispatcher = provider.GetRequiredService<IToolDispatcher>();
        Assert.IsType<ToolRegistry>(dispatcher);
        Assert.Equal(6, provider.GetServices<ITool>().Count());
        Assert.Equal(6, dispatcher.GetTools().Count);
    }

    [Fact]
    public void Registry_RejectsDuplicateToolNames()
    {
        var tools = new ITool[] { new ListFilesTool(), new ListFilesTool() };

        var exception = Assert.Throws<InvalidOperationException>(
            () => new ToolRegistry(tools, NullLogger<ToolRegistry>.Instance));

        Assert.Contains("list_files", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Registry_RejectsInvalidToolName()
    {
        var tools = new ITool[] { new InvalidNameTool() };

        var exception = Assert.Throws<InvalidOperationException>(
            () => new ToolRegistry(tools, NullLogger<ToolRegistry>.Instance));

        Assert.Contains("lowercase snake_case", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{", "invalid_arguments")]
    [InlineData("[]", "invalid_arguments")]
    [InlineData("\"text\"", "invalid_arguments")]
    [InlineData("{}", "invalid_arguments")]
    [InlineData("{\"path\":42}", "invalid_arguments")]
    [InlineData("{\"path\":\"README.md\",\"max_lines\":\"5\"}", "invalid_arguments")]
    [InlineData("{\"path\":\"README.md\",\"max_lines\":0}", "invalid_arguments")]
    [InlineData("{\"path\":\"README.md\",\"max_lines\":1001}", "invalid_arguments")]
    [InlineData("{\"path\":\"README.md\",\"start_line\":0}", "invalid_arguments")]
    [InlineData("{\"path\":\"README.md\",\"unknown\":true}", "invalid_arguments")]
    public async Task ValidateAndDispatch_RejectInvalidArgumentsWithoutExecuting(string argumentsJson, string expectedCode)
    {
        var registry = CreateRegistry();
        var call = new ToolCall("call-1", "read_file", argumentsJson);

        var validation = registry.Validate(call);
        var result = await registry.DispatchAsync(call, CreateContext(Path.GetTempPath()));

        Assert.False(validation.IsValid);
        Assert.Equal(expectedCode, validation.ErrorCode);
        Assert.False(result.Success);
        Assert.Equal(expectedCode, result.ErrorCode);
        Assert.Contains("read_file", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DispatchAsync_UnknownTool_ReturnsStructuredFailure()
    {
        var registry = CreateRegistry();
        var call = new ToolCall("call-1", "delete_file", """{"path":"README.md"}""");

        var validation = registry.Validate(call);
        var result = await registry.DispatchAsync(call, CreateContext(Path.GetTempPath()));

        Assert.False(validation.IsValid);
        Assert.Equal("unknown_tool", validation.ErrorCode);
        Assert.False(result.Success);
        Assert.Equal("unknown_tool", result.ErrorCode);
        Assert.Contains("not registered", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("read_file", result.ErrorMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_EmptyToolName_IsRejected()
    {
        var registry = CreateRegistry();

        var validation = registry.Validate(new ToolCall("call-1", "  ", "{}"));

        Assert.False(validation.IsValid);
        Assert.Equal("invalid_tool_call", validation.ErrorCode);
    }

    internal static ToolRegistry CreateRegistry(params ITool[] additionalTools)
    {
        var tools = new List<ITool>
        {
            new ListFilesTool(),
            new ReadFileTool(),
            new SearchFilesTool(),
            new GetFileInfoTool(),
            new GetProjectStructureTool(),
        };
        tools.AddRange(additionalTools);
        return new ToolRegistry(tools, NullLogger<ToolRegistry>.Instance);
    }

    private static ToolExecutionContext CreateContext(string workspaceRoot) => new()
    {
        WorkspaceRoot = workspaceRoot,
    };

    private sealed class InvalidNameTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "Not Valid!",
            Description = "Invalid name test tool.",
            ParametersSchemaJson = """{"type":"object"}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(ToolResult.Ok("never called"));
    }
}
