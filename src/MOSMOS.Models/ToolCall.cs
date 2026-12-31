namespace MOSMOS.Models;

/// <summary>
/// One tool invocation requested by a model, normalized across provider protocols. <see cref="ArgumentsJson"/> is the
/// raw JSON text the model produced for the tool arguments (normally a JSON object).
/// </summary>
public sealed record ToolCall(string Id, string Name, string ArgumentsJson)
{
    /// <summary>
    /// Provider-issued signature that must be echoed back with this call when replaying history (for example the
    /// Gemini <c>thoughtSignature</c> attached to a streamed <c>functionCall</c> part).
    /// </summary>
    public string? ThoughtSignature { get; init; }
}
