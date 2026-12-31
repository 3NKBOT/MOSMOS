namespace MOSMOS.Models;

/// <summary>A single provider-neutral message in a conversation.</summary>
public sealed record ChatMessage(ChatRole Role, string Content)
{
    /// <summary>Tool calls requested by an assistant message. Null when the assistant did not request tools.</summary>
    public IReadOnlyList<ToolCall>? ToolCalls { get; init; }

    /// <summary>For <see cref="ChatRole.Tool"/> messages: the id of the assistant tool call being answered.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>
    /// For <see cref="ChatRole.Tool"/> messages: the tool name. Used by protocols (Ollama) that key tool results by name.
    /// Also set on synthetic user messages that deliver tool-produced images so compaction keeps them with the tool exchange.
    /// </summary>
    public string? ToolName { get; init; }

    /// <summary>Images attached to a user message. Providers that do not support image input reject these safely.</summary>
    public IReadOnlyList<ImageAttachment>? Images { get; init; }

    /// <summary>Wire-format role name shared by the Ollama and OpenAI-compatible protocols.</summary>
    public string RoleName => Role switch
    {
        ChatRole.System => "system",
        ChatRole.User => "user",
        ChatRole.Assistant => "assistant",
        ChatRole.Tool => "tool",
        _ => throw new ArgumentOutOfRangeException(nameof(Role), Role, "Unsupported chat role."),
    };
}
