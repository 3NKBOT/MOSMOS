using MOSMOS.Core.Catalog;
using MOSMOS.Core.Exceptions;
using MOSMOS.Core.Services;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Core;

public sealed class ChatServiceTests
{
    private static readonly AppSettings Defaults = AppSettingsDefaults.Create();

    [Fact]
    public async Task StreamAsync_StreamsDeltasThenCompletedFromTheResolvedAdapter()
    {
        ProviderConfiguration? seenConfiguration = null;
        ChatRequest? seenRequest = null;
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (configuration, request, _) =>
            {
                seenConfiguration = configuration;
                seenRequest = request;
                return TestStreams.From(
                    ChatStreamEvent.Delta("Hello"),
                    ChatStreamEvent.Delta(" world"),
                    ChatStreamEvent.Completed("stop", 12, 3));
            },
        };
        var service = CreateService(Defaults, provider);
        var request = new ChatRequest
        {
            ModelId = "llama3.2",
            Messages = [new ChatMessage(ChatRole.User, "Hi")],
            Temperature = 0.2,
        };

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", request));

        Assert.Equal(3, events.Count);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[0].Kind);
        Assert.Equal("Hello", events[0].TextDelta);
        Assert.Equal(" world", events[1].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[2].Kind);
        Assert.Equal("stop", events[2].FinishReason);
        Assert.Equal(12, events[2].PromptTokens);
        Assert.Equal(3, events[2].CompletionTokens);
        Assert.NotNull(seenConfiguration);
        Assert.Equal("http://localhost:11434", seenConfiguration!.BaseUrl);
        Assert.Same(request, seenRequest);
    }

    [Fact]
    public async Task StreamAsync_DisabledProvider_ThrowsWithoutCallingAdapter()
    {
        var adapterCalled = false;
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                adapterCalled = true;
                return TestStreams.From(ChatStreamEvent.Completed());
            },
        };
        var defaults = AppSettingsDefaults.Create();
        var settings = defaults with
        {
            Providers = [defaults.Providers[0] with { IsEnabled = false }, defaults.Providers[1]],
        };
        var service = CreateService(settings, provider);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest())));

        Assert.Contains("disabled", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(adapterCalled);
    }

    [Fact]
    public async Task StreamAsync_UnknownProvider_ThrowsProviderException()
    {
        var provider = new FakeChatProvider { Kind = ProviderKind.Ollama };
        var service = CreateService(Defaults, provider);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("missing-provider", CreateRequest())));

        Assert.Contains("not configured", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StreamAsync_EmptyModelId_ThrowsArgumentException()
    {
        var provider = new FakeChatProvider { Kind = ProviderKind.Ollama };
        var service = CreateService(Defaults, provider);
        var request = new ChatRequest
        {
            ModelId = " ",
            Messages = [new ChatMessage(ChatRole.User, "Hi")],
        };

        await Assert.ThrowsAsync<ArgumentException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", request)));
    }

    [Fact]
    public async Task StreamAsync_NoMessages_ThrowsArgumentException()
    {
        var provider = new FakeChatProvider { Kind = ProviderKind.Ollama };
        var service = CreateService(Defaults, provider);
        var request = new ChatRequest { ModelId = "llama3.2", Messages = [] };

        await Assert.ThrowsAsync<ArgumentException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", request)));
    }

    [Fact]
    public async Task StreamAsync_AdapterOmitsCompleted_SynthesizesTerminalEvent()
    {
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) => TestStreams.From(ChatStreamEvent.Delta("partial")),
        };
        var service = CreateService(Defaults, provider);

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest()));

        Assert.Equal(2, events.Count);
        Assert.Equal("partial", events[0].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[1].Kind);
    }

    [Fact]
    public async Task StreamAsync_AlreadyCancelledToken_ThrowsOperationCanceledException()
    {
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) => TestStreams.From(
                ChatStreamEvent.Delta("never delivered"),
                ChatStreamEvent.Completed()),
        };
        var service = CreateService(Defaults, provider);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest(), cts.Token)));
    }

    [Fact]
    public async Task StreamAsync_AppliesProviderMaxOutputTokensOnlyWhenRequestDoesNotSpecifyOne()
    {
        var seen = new List<ChatRequest>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, request, _) =>
            {
                seen.Add(request);
                return TestStreams.From(ChatStreamEvent.Completed());
            },
        };
        var defaults = AppSettingsDefaults.Create();
        var settings = defaults with
        {
            Providers = [defaults.Providers[0] with { MaxOutputTokens = 2048 }, defaults.Providers[1]],
        };
        var service = CreateService(settings, provider);

        await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest()));
        await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest() with { MaxOutputTokens = 512 }));

        Assert.Equal(2, seen.Count);
        Assert.Equal(2048, seen[0].MaxOutputTokens);
        Assert.Equal(512, seen[1].MaxOutputTokens);
    }

    [Fact]
    public void SupportsImages_UsesProviderAdapterAndRejectsUnknownOrEmptyInputs()
    {
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            SupportsImagesHandler = (modelId, model) => model?.SupportsVision == true || modelId == "llava",
        };
        var service = CreateService(Defaults, provider);

        Assert.True(service.SupportsImages("ollama-local", "llava"));
        Assert.False(service.SupportsImages("ollama-local", "llama3.2"));
        Assert.False(service.SupportsImages("missing-provider", "llava"));
        Assert.False(service.SupportsImages("ollama-local", " "));
        Assert.False(service.SupportsImages("", "llava"));
    }

    [Fact]
    public void SupportsImages_ReadsVisionCapabilityFromMetadataCache_AndUnknownAdapterReturnsFalse()
    {
        var cache = new ModelMetadataCache();
        cache.Update(
            "ollama-local",
            [new ModelDescriptor("ollama-local", "Ollama (local)", "custom-vision", "custom-vision") { SupportsVision = true }]);
        var provider = new FakeChatProvider { Kind = ProviderKind.Ollama };
        var service = new ChatService(
            new FakeSettingsService(Defaults),
            new ChatProviderRegistry([provider]),
            NullLogger<ChatService>.Instance,
            cache);

        Assert.True(service.SupportsImages("ollama-local", "custom-vision"));
        Assert.False(service.SupportsImages("ollama-local", "unknown-model"));

        var noAdapter = new ChatService(
            new FakeSettingsService(Defaults),
            new ChatProviderRegistry([]),
            NullLogger<ChatService>.Instance,
            cache);
        Assert.False(noAdapter.SupportsImages("ollama-local", "custom-vision"));
    }

    private static ChatService CreateService(AppSettings settings, FakeChatProvider provider) =>
        new(new FakeSettingsService(settings), new ChatProviderRegistry([provider]), NullLogger<ChatService>.Instance);

    private static ChatRequest CreateRequest() => new()
    {
        ModelId = "llama3.2",
        Messages = [new ChatMessage(ChatRole.User, "Hi")],
    };
}
