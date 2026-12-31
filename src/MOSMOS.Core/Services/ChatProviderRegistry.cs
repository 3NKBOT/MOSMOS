using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Exceptions;
using MOSMOS.Models;

namespace MOSMOS.Core.Services;

/// <summary>Resolves protocol adapters from the dependency-injection container.</summary>
public sealed class ChatProviderRegistry : IChatProviderRegistry
{
    private readonly IReadOnlyDictionary<ProviderKind, IChatProvider> _providers;

    public ChatProviderRegistry(IEnumerable<IChatProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        var map = new Dictionary<ProviderKind, IChatProvider>();
        foreach (var provider in providers)
        {
            if (!map.TryAdd(provider.Kind, provider))
            {
                throw new InvalidOperationException($"More than one chat provider adapter is registered for {provider.Kind}.");
            }
        }

        _providers = map;
    }

    public IChatProvider Resolve(ProviderKind kind)
    {
        if (_providers.TryGetValue(kind, out var provider))
        {
            return provider;
        }

        throw new ProviderException($"No chat provider adapter is registered for protocol '{kind}'.");
    }
}
