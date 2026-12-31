using MOSMOS.Models;

namespace MOSMOS.Core.Mcp;

public sealed record McpToolDescriptor(string Name, string Description, string InputSchemaJson);

public interface IMcpClient
{
    Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default);
    Task<ToolResult> CallToolAsync(string toolName, string argumentsJson, CancellationToken cancellationToken = default);
}

/// <summary>
/// Adapts an <see cref="IMcpClient"/> to MOSMOS's <see cref="ToolDefinition"/> and <see cref="ToolResult"/> contracts.
/// </summary>
public sealed class McpToolBridge(IMcpClient client)
{
    public async Task<IReadOnlyList<ToolDefinition>> GetToolDefinitionsAsync(CancellationToken cancellationToken = default)
    {
        var tools = await client.ListToolsAsync(cancellationToken).ConfigureAwait(false);
        return tools.Select(t => new ToolDefinition
        {
            Name = t.Name,
            Description = t.Description,
            ParametersSchemaJson = string.IsNullOrWhiteSpace(t.InputSchemaJson) ? "{}" : t.InputSchemaJson,
        }).ToList();
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        return client.CallToolAsync(call.Name, call.ArgumentsJson, cancellationToken);
    }
}
