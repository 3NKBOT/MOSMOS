using MOSMOS.Models;

namespace MOSMOS.Core.Abstractions;

/// <summary>Maps a configured protocol family to its registered adapter.</summary>
public interface IChatProviderRegistry
{
    /// <exception cref="Exceptions.ProviderException">No adapter is registered for the requested protocol.</exception>
    IChatProvider Resolve(ProviderKind kind);
}
