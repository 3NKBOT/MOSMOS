using MOSMOS.Models;

namespace MOSMOS.Core.Abstractions;

/// <summary>
/// Provider-neutral adapter for one model wire protocol. Implementations live in MOSMOS.Infrastructure;
/// the agent and chat layers depend only on this interface.
/// </summary>
public interface IChatProvider
{
    ProviderKind Kind { get; }

    Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(ProviderConfiguration provider, CancellationToken cancellationToken);

    /// <summary>
    /// Streams a chat completion. On success the final event is always <see cref="ChatStreamEventKind.Completed"/>.
    /// Failures are reported by throwing <see cref="Exceptions.ProviderException"/> or by honouring cancellation.
    /// </summary>
    IAsyncEnumerable<ChatStreamEvent> StreamChatAsync(ProviderConfiguration provider, ChatRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Whether this adapter/model combination accepts image input. The selected catalog descriptor, when known,
    /// takes precedence over the adapter's own name-based fallback.
    /// </summary>
    bool SupportsImages(string modelId, ModelDescriptor? model) => model?.SupportsVision == true;
}
