namespace MOSMOS.Models;

/// <summary>Provider-neutral description of a tool that is offered to a model.</summary>
public sealed record ToolDefinition
{
    /// <summary>Unique, lowercase snake_case tool name.</summary>
    public required string Name { get; init; }

    public required string Description { get; init; }

    /// <summary>JSON Schema text describing the single object argument passed to the tool.</summary>
    public required string ParametersSchemaJson { get; init; }
}
