using System.Runtime.CompilerServices;
using MOSMOS.Core.Catalog;
using MOSMOS.Core.Exceptions;
using MOSMOS.Core.Services;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Core;

public sealed class ChatServiceResilienceTests
{
    [Fact]
    public async Task StreamAsync_RetriesTransientFailuresBeforeAnyEventWithExponentialBackoff()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                attempts++;
                return attempts switch
                {
                    1 => FailAsync("service unavailable", 503),
                    2 => FailAsync("bad gateway", 502, transient: true),
                    _ => TestStreams.From(ChatStreamEvent.Delta("recovered"), ChatStreamEvent.Completed("stop", 4, 2)),
                };
            },
        };
        var service = CreateService(WithRetries(AppSettingsDefaults.Create(), 2), [provider], delays);

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest()));

        Assert.Equal(3, attempts);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(800) }, delays);
        Assert.Equal("recovered", events[0].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[^1].Kind);
        Assert.Equal(4, events[^1].PromptTokens);
    }

    [Fact]
    public async Task StreamAsync_PromptProgressBeforeFailure_StillRetries()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                attempts++;
                return attempts == 1
                    ? ProgressThenFailAsync()
                    : TestStreams.From(ChatStreamEvent.Delta("recovered"), ChatStreamEvent.Completed("stop", 4, 2));
            },
        };
        var service = CreateService(WithRetries(AppSettingsDefaults.Create(), 1), [provider], delays);

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest()));

        Assert.Equal(2, attempts);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(400) }, delays);
        Assert.Single(events, item => item.Kind == ChatStreamEventKind.PromptProgress);
        Assert.Equal("recovered", events[^2].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[^1].Kind);
    }

    [Fact]
    public async Task StreamAsync_RetriesSynchronousTransientAdapterFailure()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new ProviderException("socket closed", isTransient: true);
                }

                return TestStreams.From(ChatStreamEvent.Delta("ok"), ChatStreamEvent.Completed());
            },
        };
        var service = CreateService(WithRetries(AppSettingsDefaults.Create(), 1), [provider], delays);

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest()));

        Assert.Equal(2, attempts);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(400) }, delays);
        Assert.Equal("ok", events[0].TextDelta);
    }

    [Fact]
    public async Task StreamAsync_DoesNotRetryNonTransientFailure()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                attempts++;
                return FailAsync("bad request", 400);
            },
        };
        var service = CreateService(WithRetries(AppSettingsDefaults.Create(), 3), [provider], delays);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest())));

        Assert.Equal(400, exception.StatusCode);
        Assert.Equal(1, attempts);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task StreamAsync_TransientRetriesExhausted_ThrowsLastFailureAfterConfiguredAttempts()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                attempts++;
                return FailAsync($"overloaded #{attempts}", 503);
            },
        };
        var service = CreateService(WithRetries(AppSettingsDefaults.Create(), 1), [provider], delays);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest())));

        Assert.Equal(2, attempts);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(400) }, delays);
        Assert.Contains("overloaded #2", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamAsync_DoesNotRetryOrFallbackAfterFirstEventWasYielded()
    {
        var primaryCalls = 0;
        var fallbackCalls = 0;
        var delays = new List<TimeSpan>();
        var primary = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                primaryCalls++;
                return PartialThenFailAsync();
            },
        };
        var fallback = new FakeChatProvider
        {
            Kind = ProviderKind.OpenAiCompatible,
            StreamHandler = (_, _, _) =>
            {
                fallbackCalls++;
                return TestStreams.From(ChatStreamEvent.Delta("fallback"), ChatStreamEvent.Completed());
            },
        };
        var settings = WithRetries(WithProviderEnabled(AppSettingsDefaults.Create(), "openai-compatible"), 2) with
        {
            FallbackProviderId = "openai-compatible",
            FallbackModelId = "backup-model",
        };
        var service = CreateService(settings, [primary, fallback], delays);

        var collected = new List<ChatStreamEvent>();
        var exception = await Assert.ThrowsAsync<ProviderException>(async () =>
        {
            await foreach (var item in service.StreamAsync("ollama-local", CreateRequest()))
            {
                collected.Add(item);
            }
        });

        Assert.Contains("connection dropped", exception.Message, StringComparison.Ordinal);
        Assert.Equal("partial", Assert.Single(collected).TextDelta);
        Assert.Equal(1, primaryCalls);
        Assert.Equal(0, fallbackCalls);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task StreamAsync_PrimaryFailureBeforeEvents_FallsBackToConfiguredProviderAndModel()
    {
        var delays = new List<TimeSpan>();
        ChatRequest? fallbackRequest = null;
        var primary = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) => FailAsync("primary offline", 503),
        };
        var fallback = new FakeChatProvider
        {
            Kind = ProviderKind.OpenAiCompatible,
            StreamHandler = (_, request, _) =>
            {
                fallbackRequest = request;
                return TestStreams.From(ChatStreamEvent.Delta("from fallback"), ChatStreamEvent.Completed("stop", 9, 4));
            },
        };
        var settings = WithRetries(WithProviderEnabled(AppSettingsDefaults.Create(), "openai-compatible"), 0) with
        {
            FallbackProviderId = "openai-compatible",
            FallbackModelId = "backup-model",
        };
        var service = CreateService(settings, [primary, fallback], delays);

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest()));

        var switched = Assert.Single(events, item => item.Kind == ChatStreamEventKind.ModelSwitched);
        Assert.Equal("openai-compatible", switched.ProviderId);
        Assert.Equal("backup-model", switched.ModelId);
        Assert.Equal("from fallback", events.Single(item => item.Kind == ChatStreamEventKind.TextDelta).TextDelta);
        Assert.Equal(9, events[^1].PromptTokens);
        Assert.Equal(4, events[^1].CompletionTokens);
        Assert.NotNull(fallbackRequest);
        Assert.Equal("backup-model", fallbackRequest!.ModelId);
        Assert.Equal("llama3.2", CreateRequest().ModelId);
    }

    [Fact]
    public async Task StreamAsync_RequestFallbackCandidates_SwitchesUntilOneSucceedsAndEmitsSwitchEvents()
    {
        var delays = new List<TimeSpan>();
        var modelsSeen = new List<string>();
        var primary = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) => FailAsync("primary offline", 503),
        };
        var fallback = new FakeChatProvider
        {
            Kind = ProviderKind.OpenAiCompatible,
            StreamHandler = (_, request, _) =>
            {
                modelsSeen.Add(request.ModelId);
                return request.ModelId == "missing-model"
                    ? FailAsync("model not found", 404)
                    : TestStreams.From(ChatStreamEvent.Delta("from backup"), ChatStreamEvent.Completed("stop", 7, 3));
            },
        };
        var settings = WithRetries(WithProviderEnabled(AppSettingsDefaults.Create(), "openai-compatible"), 0);
        var service = CreateService(settings, [primary, fallback], delays);
        var request = CreateRequest() with
        {
            FallbackModels =
            [
                new ModelDescriptor("openai-compatible", "OpenAI-compatible", "missing-model", "missing-model · OpenAI-compatible"),
                new ModelDescriptor("openai-compatible", "OpenAI-compatible", "backup-model", "backup-model · OpenAI-compatible")
                {
                    ContextWindowTokens = 64_000,
                },
            ],
        };

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", request));

        Assert.Equal(["missing-model", "backup-model"], modelsSeen);
        var switches = events.Where(item => item.Kind == ChatStreamEventKind.ModelSwitched).ToList();
        Assert.Equal(2, switches.Count);
        Assert.Equal("missing-model", switches[0].ModelId);
        Assert.Equal("primary offline", switches[0].SwitchReason);
        Assert.Equal("backup-model", switches[1].ModelId);
        Assert.Contains("model not found", switches[1].SwitchReason, StringComparison.Ordinal);
        Assert.Equal(64_000, switches[1].ContextWindowTokens);
        Assert.Equal("from backup", events.Single(item => item.Kind == ChatStreamEventKind.TextDelta).TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[^1].Kind);
        Assert.Equal(7, events[^1].PromptTokens);
    }

    [Fact]
    public async Task StreamAsync_AllFallbackCandidatesFail_ReportsEveryFailure()
    {
        var delays = new List<TimeSpan>();
        var primary = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) => FailAsync("primary offline", 503),
        };
        var fallback = new FakeChatProvider
        {
            Kind = ProviderKind.OpenAiCompatible,
            StreamHandler = (_, request, _) => FailAsync($"{request.ModelId} unavailable", 404),
        };
        var settings = WithRetries(WithProviderEnabled(AppSettingsDefaults.Create(), "openai-compatible"), 0);
        var service = CreateService(settings, [primary, fallback], delays);
        var request = CreateRequest() with
        {
            FallbackModels =
            [
                new ModelDescriptor("openai-compatible", "OpenAI-compatible", "first-backup", "first-backup"),
                new ModelDescriptor("openai-compatible", "OpenAI-compatible", "second-backup", "second-backup"),
            ],
        };

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", request)));

        Assert.Contains("primary offline", exception.Message, StringComparison.Ordinal);
        Assert.Contains("first-backup unavailable", exception.Message, StringComparison.Ordinal);
        Assert.Contains("second-backup unavailable", exception.Message, StringComparison.Ordinal);
        Assert.Equal(404, exception.StatusCode);
    }

    [Fact]
    public async Task StreamAsync_FallbackFails_ReportsPrimaryAndFallbackFailures()
    {
        var delays = new List<TimeSpan>();
        var primary = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) => FailAsync("primary offline", 503, transient: true),
        };
        var fallback = new FakeChatProvider
        {
            Kind = ProviderKind.OpenAiCompatible,
            StreamHandler = (_, _, _) => FailAsync("fallback overloaded", 500, transient: true),
        };
        var settings = WithRetries(WithProviderEnabled(AppSettingsDefaults.Create(), "openai-compatible"), 0) with
        {
            FallbackProviderId = "openai-compatible",
            FallbackModelId = "backup-model",
        };
        var service = CreateService(settings, [primary, fallback], delays);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest())));

        Assert.Contains("primary offline", exception.Message, StringComparison.Ordinal);
        Assert.Contains("also failed", exception.Message, StringComparison.Ordinal);
        Assert.Contains("fallback overloaded", exception.Message, StringComparison.Ordinal);
        Assert.Equal(500, exception.StatusCode);
        Assert.True(exception.IsTransient);
    }

    [Fact]
    public async Task StreamAsync_DisabledFallbackProvider_ExplainsBothFailures()
    {
        var delays = new List<TimeSpan>();
        var primary = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) => FailAsync("primary offline", 503),
        };
        var settings = WithRetries(AppSettingsDefaults.Create(), 0) with
        {
            FallbackProviderId = "anthropic",
            FallbackModelId = "claude-sonnet-4-5",
        };
        var service = CreateService(settings, [primary], delays);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest())));

        Assert.Contains("primary offline", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Fallback provider 'Anthropic' is disabled.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamAsync_SameFallbackSelection_DoesNotRepeatTheSameRequest()
    {
        var primaryCalls = 0;
        var delays = new List<TimeSpan>();
        var primary = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                primaryCalls++;
                return FailAsync("same failure", 503);
            },
        };
        var settings = WithRetries(AppSettingsDefaults.Create(), 0) with
        {
            FallbackProviderId = "ollama-local",
            FallbackModelId = "llama3.2",
        };
        var service = CreateService(settings, [primary], delays);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateRequest())));

        Assert.Equal(1, primaryCalls);
        Assert.DoesNotContain("Fallback", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamAsync_InvalidImageAttachment_ThrowsArgumentExceptionBeforeCallingAdapter()
    {
        var calls = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                calls++;
                return TestStreams.From(ChatStreamEvent.Completed());
            },
        };
        var service = CreateService(AppSettingsDefaults.Create(), [provider], delays);
        var request = new ChatRequest
        {
            ModelId = "llava",
            Messages =
            [
                new ChatMessage(ChatRole.User, "Describe")
                {
                    Images = [new ImageAttachment("image/bmp", "iVBORw0KGgo=")],
                },
            ],
        };

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", request)));

        Assert.Contains("Unsupported image type", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task StreamAsync_ImagesOnNonVisionModel_ThrowWithoutCallingAdapter()
    {
        var calls = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, _, _) =>
            {
                calls++;
                return TestStreams.From(ChatStreamEvent.Completed());
            },
        };
        var service = CreateService(AppSettingsDefaults.Create(), [provider], delays);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateImageRequest("llama3.2"))));

        Assert.Contains("does not support image input", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task StreamAsync_ImagesOnVisionModel_PassAttachmentsToAdapter()
    {
        ChatRequest? seen = null;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            SupportsImagesHandler = (_, _) => true,
            StreamHandler = (_, request, _) =>
            {
                seen = request;
                return TestStreams.From(ChatStreamEvent.Delta("a cat"), ChatStreamEvent.Completed());
            },
        };
        var service = CreateService(AppSettingsDefaults.Create(), [provider], delays);

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateImageRequest("llava")));

        Assert.Equal("a cat", events[0].TextDelta);
        Assert.NotNull(seen);
        var attachment = Assert.Single(seen!.Messages[0].Images!);
        Assert.Equal("image/png", attachment.MediaType);
        Assert.Equal("iVBORw0KGgo=", attachment.Base64Data);
    }

    [Fact]
    public async Task StreamAsync_ImageCapabilityComesFromCachedModelMetadata()
    {
        var delays = new List<TimeSpan>();
        var cache = new ModelMetadataCache();
        cache.Update(
            "ollama-local",
            [new ModelDescriptor("ollama-local", "Ollama (local)", "custom-vision", "custom-vision") { SupportsVision = true }]);
        ChatRequest? seen = null;
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, request, _) =>
            {
                seen = request;
                return TestStreams.From(ChatStreamEvent.Delta("described"), ChatStreamEvent.Completed());
            },
        };
        var service = CreateService(AppSettingsDefaults.Create(), [provider], delays, cache);

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", CreateImageRequest("custom-vision")));

        Assert.Equal("described", events[0].TextDelta);
        Assert.Empty(delays);
        Assert.True(seen?.SupportsVision);
    }

    private static ChatService CreateService(
        AppSettings settings,
        IEnumerable<FakeChatProvider> providers,
        List<TimeSpan> delays,
        IModelMetadataCache? cache = null) =>
        new(
            new FakeSettingsService(settings),
            new ChatProviderRegistry(providers.Cast<MOSMOS.Core.Abstractions.IChatProvider>()),
            NullLogger<ChatService>.Instance,
            cache,
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

    private static AppSettings WithRetries(AppSettings settings, int retries) => settings with { RequestRetries = retries };

    private static AppSettings WithProviderEnabled(AppSettings settings, string providerId) => settings with
    {
        Providers = settings.Providers
            .Select(provider => string.Equals(provider.Id, providerId, StringComparison.OrdinalIgnoreCase)
                ? provider with { IsEnabled = true }
                : provider)
            .ToList(),
    };

    private static ChatRequest CreateRequest() => new()
    {
        ModelId = "llama3.2",
        Messages = [new ChatMessage(ChatRole.User, "Hi")],
    };

    private static ChatRequest CreateImageRequest(string modelId) => new()
    {
        ModelId = modelId,
        Messages =
        [
            new ChatMessage(ChatRole.User, "What is in this image?")
            {
                Images = [new ImageAttachment("image/png", "iVBORw0KGgo=", "shot.png")],
            },
        ],
    };

    private static async IAsyncEnumerable<ChatStreamEvent> FailAsync(
        string message,
        int? statusCode = null,
        bool transient = false,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        if (message.Length >= 0)
        {
            throw new ProviderException(message, statusCode, isTransient: transient);
        }

        yield break;
    }

    private static async IAsyncEnumerable<ChatStreamEvent> PartialThenFailAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return ChatStreamEvent.Delta("partial");
        throw new ProviderException("connection dropped", isTransient: true);
    }

    private static async IAsyncEnumerable<ChatStreamEvent> ProgressThenFailAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return ChatStreamEvent.ForPromptProgress(100, 0, 50, TimeSpan.FromMilliseconds(500));
        throw new ProviderException("connection dropped while processing the prompt", isTransient: true);
    }
}
