using MOSMOS.Core.Exceptions;
using MOSMOS.Core.Services;
using MOSMOS.Models;

namespace MOSMOS.Tests.Core;

public sealed class ChatProviderRegistryTests
{
    [Fact]
    public void Resolve_ReturnsAdapterRegisteredForProtocol()
    {
        var ollama = new FakeChatProvider { Kind = ProviderKind.Ollama };
        var compatible = new FakeChatProvider { Kind = ProviderKind.OpenAiCompatible };
        var registry = new ChatProviderRegistry([ollama, compatible]);

        Assert.Same(ollama, registry.Resolve(ProviderKind.Ollama));
        Assert.Same(compatible, registry.Resolve(ProviderKind.OpenAiCompatible));
    }

    [Fact]
    public void Resolve_UnknownProtocol_ThrowsProviderException()
    {
        var registry = new ChatProviderRegistry([]);

        var exception = Assert.Throws<ProviderException>(() => registry.Resolve(ProviderKind.Ollama));

        Assert.Contains("No chat provider adapter", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_RejectsTwoAdaptersForTheSameProtocol()
    {
        var first = new FakeChatProvider { Kind = ProviderKind.Ollama };
        var second = new FakeChatProvider { Kind = ProviderKind.Ollama };

        var exception = Assert.Throws<InvalidOperationException>(() => new ChatProviderRegistry([first, second]));

        Assert.Contains("More than one chat provider adapter", exception.Message, StringComparison.Ordinal);
    }
}
