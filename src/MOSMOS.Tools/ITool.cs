using MOSMOS.Models;

namespace MOSMOS.Tools;

/// <summary>A tool the agent may call. Implementations validate raw model arguments and execute inside the workspace.</summary>
public interface ITool
{
    ToolDefinition Definition { get; }

    /// <summary>Validates raw JSON arguments against this tool's schema. Never throws for malformed model output.</summary>
    ToolArgumentValidationResult ValidateArguments(string? argumentsJson);

    /// <summary>Executes the tool. Expected failures are returned as unsuccessful results; cancellation is thrown.</summary>
    Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken);
}

/// <summary>Result of validating raw tool arguments.</summary>
public sealed record ToolArgumentValidationResult(bool IsValid, string? ErrorMessage = null)
{
    public static ToolArgumentValidationResult Valid { get; } = new(true);

    public static ToolArgumentValidationResult Invalid(string errorMessage) => new(false, errorMessage);
}

/// <summary>One validated tool call together with its authorization context.</summary>
public sealed record ToolInvocation(ToolCall Call, ToolExecutionContext Context);
