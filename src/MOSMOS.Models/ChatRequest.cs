namespace MOSMOS.Models;

/// <summary>A provider-neutral chat completion request.</summary>
public sealed record ChatRequest
{
    public required string ModelId { get; init; }

    public required IReadOnlyList<ChatMessage> Messages { get; init; }

    /// <summary>Sampling temperature. When null, the provider default is used.</summary>
    public double? Temperature { get; init; }

    /// <summary>Tools the model may call. When null or empty, no tool definitions are sent and native tool calling is off.</summary>
    public IReadOnlyList<ToolDefinition>? Tools { get; init; }

    /// <summary>Optional maximum number of output tokens. Providers with a required output cap use a safe default when null.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>Resolved vision capability from provider metadata, set by ChatService for image requests; null lets adapters fall back to name heuristics.</summary>
    public bool? SupportsVision { get; init; }

    /// <summary>
    /// Optional ordered fallback models tried when the primary provider/model fails before any substantive output.
    /// The agent sets this so a run can continue on another available model instead of failing.
    /// </summary>
    public IReadOnlyList<ModelDescriptor>? FallbackModels { get; init; }
}
