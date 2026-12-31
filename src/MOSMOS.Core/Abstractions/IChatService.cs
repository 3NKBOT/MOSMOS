using MOSMOS.Models;

namespace MOSMOS.Core.Abstractions;

/// <summary>Application-facing streaming chat entry point. It resolves provider settings and delegates to an adapter.</summary>
public interface IChatService
{
    IAsyncEnumerable<ChatStreamEvent> StreamAsync(string providerId, ChatRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the selected provider/model accepts image input. The agent loop uses this to decide whether images
    /// produced by tools (screenshots) can be attached to the next request.
    /// </summary>
    bool SupportsImages(string providerId, string modelId) => false;
}
