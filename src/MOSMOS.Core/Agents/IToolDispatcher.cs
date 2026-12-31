using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

/// <summary>Tools offered to a model and the single validation/dispatch entry point used by the agent loop.</summary>
public interface IToolDispatcher
{
    /// <summary>Definitions advertised to the model. The order is stable for a given registry.</summary>
    IReadOnlyList<ToolDefinition> GetTools();

    /// <summary>Checks that the tool exists and its raw arguments satisfy the tool's schema. Never executes the tool.</summary>
    ToolCallValidation Validate(ToolCall call);

    /// <summary>
    /// Validates and executes a tool call. Expected failures (unknown tool, invalid arguments, denied path, I/O errors)
    /// are returned as unsuccessful <see cref="ToolResult"/> values; only cancellation is thrown.
    /// </summary>
    Task<ToolResult> DispatchAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default);
}
