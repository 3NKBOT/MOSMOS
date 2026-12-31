using System.Net.Http;
using System.Text;
using MOSMOS.Core.Abstractions;
using MOSMOS.Models;

namespace MOSMOS.Tests;

internal sealed record CapturedRequest(
    HttpMethod Method,
    string? Uri,
    string? Authorization,
    string? Accept,
    string? Body)
{
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>Deterministic HTTP transport: records every request and returns whatever the test responder builds.</summary>
internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
    private readonly List<CapturedRequest> _requests = [];

    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder ?? throw new ArgumentNullException(nameof(responder));
    }

    public IReadOnlyList<CapturedRequest> Requests => _requests;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }
        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
        }

        _requests.Add(new CapturedRequest(
            request.Method,
            request.RequestUri?.AbsoluteUri,
            request.Headers.Authorization?.ToString(),
            request.Headers.Accept.ToString(),
            body)
        {
            Headers = headers,
        });

        return await _responder(request, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class StubHttpClientFactory : IHttpClientFactory
{
    private readonly HttpMessageHandler _handler;

    public StubHttpClientFactory(HttpMessageHandler handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false)
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };
}

internal static class HttpTestResponses
{
    public static HttpResponseMessage Json(string json, System.Net.HttpStatusCode statusCode = System.Net.HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    public static HttpResponseMessage Text(string text, string mediaType, System.Net.HttpStatusCode statusCode = System.Net.HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(text, Encoding.UTF8, mediaType),
        };
}

internal sealed class FakeChatProvider : IChatProvider
{
    public ProviderKind Kind { get; init; } = ProviderKind.Ollama;

    public Func<ProviderConfiguration, CancellationToken, Task<IReadOnlyList<ModelDescriptor>>> ModelsHandler { get; init; } =
        (_, _) => Task.FromResult<IReadOnlyList<ModelDescriptor>>([]);

    public Func<ProviderConfiguration, ChatRequest, CancellationToken, IAsyncEnumerable<ChatStreamEvent>> StreamHandler { get; init; } =
        (_, _, _) => throw new NotSupportedException("StreamHandler was not configured for this test.");

    public Func<string, ModelDescriptor?, bool>? SupportsImagesHandler { get; init; }

    public bool SupportsImages(string modelId, ModelDescriptor? model) =>
        SupportsImagesHandler?.Invoke(modelId, model) ?? model?.SupportsVision == true;

    public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(ProviderConfiguration provider, CancellationToken cancellationToken) =>
        ModelsHandler(provider, cancellationToken);

    public IAsyncEnumerable<ChatStreamEvent> StreamChatAsync(ProviderConfiguration provider, ChatRequest request, CancellationToken cancellationToken) =>
        StreamHandler(provider, request, cancellationToken);
}

internal static class TestStreams
{
    public static async IAsyncEnumerable<ChatStreamEvent> From(params ChatStreamEvent[] events)
    {
        foreach (var item in events)
        {
            await Task.Yield();
            yield return item;
        }
    }
}

internal static class StreamAssertions
{
    public static async Task<List<ChatStreamEvent>> CollectAsync(IAsyncEnumerable<ChatStreamEvent> stream)
    {
        var events = new List<ChatStreamEvent>();
        await foreach (var item in stream)
        {
            events.Add(item);
        }

        return events;
    }
}

internal sealed class FakeSettingsService : ISettingsService
{
    public FakeSettingsService(AppSettings settings)
    {
        Current = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public AppSettings Current { get; private set; }

    public string? LastLoadWarning { get; init; }

    public List<AppSettings> SavedSnapshots { get; } = [];

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        Current = settings;
        SavedSnapshots.Add(settings);
        return Task.CompletedTask;
    }
}
