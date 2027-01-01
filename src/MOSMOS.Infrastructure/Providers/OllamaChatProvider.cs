using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Exceptions;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Infrastructure.Providers;

/// <summary>Ollama native API adapter: GET /api/tags for models and streaming NDJSON from POST /api/chat.</summary>
public sealed class OllamaChatProvider : IChatProvider
{
    private const string Label = "Ollama";

    private static int _globalNextCallId;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<OllamaChatProvider> _logger;

    public OllamaChatProvider(IHttpClientFactory httpClientFactory, ILogger<OllamaChatProvider> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ProviderKind Kind => ProviderKind.Ollama;

    public bool SupportsImages(string modelId, ModelDescriptor? model) =>
        model?.SupportsVision ?? ModelVisionHeuristics.IsLikelyVisionModel(modelId);

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(
        ProviderConfiguration provider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var baseUrl = ProviderHttp.NormalizeBaseUrl(provider, Label);
        using var timeout = ProviderHttp.CreateTimeout(provider, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/tags");
        var client = _httpClientFactory.CreateClient(MOSMOSHttpClients.Provider);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw ProviderHttp.Timeout(Label, provider.TimeoutSeconds);
        }
        catch (HttpRequestException ex)
        {
            throw ProviderHttp.NetworkFailure(Label, baseUrl, ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await ProviderHttp.ReadErrorBodyAsync(
                    response,
                    timeout,
                    cancellationToken,
                    Label,
                    provider.TimeoutSeconds).ConfigureAwait(false);
                throw ProviderHttp.HttpFailure(Label, response, body);
            }

            OllamaTagsResponse? parsed;
            try
            {
                parsed = await response.Content
                    .ReadFromJsonAsync<OllamaTagsResponse>(ProviderHttp.JsonOptions, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw ProviderHttp.Timeout(Label, provider.TimeoutSeconds);
            }
            catch (JsonException ex)
            {
                throw new ProviderException($"{Label} returned a model list that could not be parsed.", innerException: ex);
            }
            catch (HttpRequestException ex)
            {
                throw ProviderHttp.Interrupted(
                    $"The connection to {Label} was interrupted while reading the model list: {ex.Message}",
                    ex);
            }

            var names = (parsed?.Models ?? [])
                .Select(model => model.Name ?? model.Model)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var metadata = await Task.WhenAll(names.Select(name =>
                FetchModelMetadataAsync(provider, baseUrl, client, name, cancellationToken))).ConfigureAwait(false);

            var models = names
                .Select((name, index) => new ModelDescriptor(provider.Id, provider.DisplayName, name, name)
                {
                    ContextWindowTokens = metadata[index].ContextWindowTokens,
                    SupportsTools = metadata[index].SupportsTools,
                    SupportsVision = metadata[index].SupportsVision,
                })
                .ToList();

            _logger.LogDebug("{Label} at {BaseUrl} reported {ModelCount} model(s).", Label, baseUrl, models.Count);
            return models;
        }
    }

    private async Task<OllamaModelMetadata> FetchModelMetadataAsync(
        ProviderConfiguration provider,
        string baseUrl,
        HttpClient client,
        string modelId,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = Math.Max(1, Math.Min(provider.TimeoutSeconds, 10));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/show")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new Dictionary<string, object?> { ["model"] = modelId }, ProviderHttp.JsonOptions),
                    Encoding.UTF8,
                    "application/json"),
            };
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return OllamaModelMetadata.Empty;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
            var root = document.RootElement;
            int? contextWindow = null;
            if (root.TryGetProperty("model_info", out var modelInfo) && modelInfo.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in modelInfo.EnumerateObject())
                {
                    if (property.Name.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.Number
                        && property.Value.TryGetInt32(out var context)
                        && context > 0)
                    {
                        contextWindow = context;
                        break;
                    }
                }
            }

            bool? supportsTools = null;
            bool? supportsVision = null;
            if (root.TryGetProperty("capabilities", out var capabilities) && capabilities.ValueKind == JsonValueKind.Array)
            {
                var names = capabilities.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .ToList();
                supportsTools = names.Contains("tools", StringComparer.OrdinalIgnoreCase);
                supportsVision = names.Contains("vision", StringComparer.OrdinalIgnoreCase);
            }

            return new OllamaModelMetadata(contextWindow, supportsTools, supportsVision);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Timed out reading Ollama metadata for model {ModelId}.", modelId);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException)
        {
            _logger.LogDebug(ex, "Could not read Ollama metadata for model {ModelId}.", modelId);
        }

        return OllamaModelMetadata.Empty;
    }

    public async IAsyncEnumerable<ChatStreamEvent> StreamChatAsync(
        ProviderConfiguration provider,
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ModelId))
        {
            throw new ArgumentException("A model id is required.", nameof(request));
        }

        var baseUrl = ProviderHttp.NormalizeBaseUrl(provider, Label);
        if (ImageAttachmentRules.HasImages(request.Messages))
        {
            var imageError = ImageAttachmentRules.ValidateMessages(request.Messages);
            if (imageError is not null)
            {
                throw new ProviderException(imageError);
            }

            if (!(request.SupportsVision ?? SupportsImages(request.ModelId, null)))
            {
                throw new ProviderException($"{Label} model '{request.ModelId}' does not support image input. Select a vision-capable model or remove the images.");
            }
        }

        using var timeout = ProviderHttp.CreateTimeout(provider, cancellationToken);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = request.ModelId,
            ["messages"] = request.Messages.Select(BuildMessage).ToArray(),
            ["stream"] = true,
        };

        var options = new Dictionary<string, object?>();
        if (request.Temperature is { } temperature)
        {
            options["temperature"] = temperature;
        }

        if (request.MaxOutputTokens is { } maxOutputTokens && maxOutputTokens > 0)
        {
            options["num_predict"] = maxOutputTokens;
        }

        // Send num_ctx explicitly so the loaded window matches the capacity MOSMOS compacts against.
        options["num_ctx"] = provider.ContextWindowTokens is > 0
            ? provider.ContextWindowTokens.Value
            : AppSettingsDefaults.DefaultContextWindowTokens;
        payload["options"] = options;

        var reasoningEffort = AppSettingsDefaults.NormalizeReasoningEffort(provider.ReasoningEffort);
        if (reasoningEffort.Length > 0)
        {
            payload["think"] = string.Equals(reasoningEffort, "off", StringComparison.Ordinal) ? false : reasoningEffort;
        }

        if (!string.IsNullOrWhiteSpace(provider.KeepAlive))
        {
            payload["keep_alive"] = provider.KeepAlive.Trim();
        }

        if (request.Tools is { Count: > 0 } tools)
        {
            payload["tools"] = BuildTools(tools);
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/chat")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload, ProviderHttp.JsonOptions),
                Encoding.UTF8,
                "application/json"),
        };

        var client = _httpClientFactory.CreateClient(MOSMOSHttpClients.Provider);

        HttpResponseMessage response;
        try
        {
            response = await client
                .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw ProviderHttp.Timeout(Label, provider.TimeoutSeconds);
        }
        catch (HttpRequestException ex)
        {
            throw ProviderHttp.NetworkFailure(Label, baseUrl, ex);
        }

        using (response)
        {
            var stream = await ProviderHttp.OpenResponseStreamAsync(
                response,
                timeout,
                cancellationToken,
                Label,
                provider.TimeoutSeconds).ConfigureAwait(false);

            await using (stream)
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                var completed = false;
                var toolCallIndex = 0;
                // Some models emit tool-call markup as assistant text that Ollama does not parse into tool_calls.
                // When tools were offered, recover those blocks; structured tool_calls still take priority.
                var inlineParser = request.Tools is { Count: > 0 } ? new InlineToolCallParser() : null;
                var hasStructuredToolCalls = false;

                while (true)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                    {
                        throw new ProviderException(
                            $"{Label} stopped sending stream events for {provider.TimeoutSeconds} seconds. Increase the provider timeout if the model needs more time.",
                            isTransient: true)
                        {
                            IsTimeout = true,
                        };
                    }
                    catch (IOException ex)
                    {
                        throw ProviderHttp.Interrupted(
                            $"The {Label} response stream was interrupted: {ex.Message}",
                            ex);
                    }

                    if (line is null)
                    {
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    // A local model may stream thinking for longer than the configured timeout.
                    // Keep the deadline for a stalled stream, restarting it on each received event.
                    timeout.CancelAfter(TimeSpan.FromSeconds(provider.TimeoutSeconds));
                    using var document = ProviderHttp.ParseEvent(line.Trim(), Label);
                    var root = document.RootElement;

                    var error = ProviderHttp.TryGetErrorMessage(root);
                    if (!string.IsNullOrEmpty(error))
                    {
                        throw new ProviderException($"{Label} error: {error}");
                    }

                    if (root.TryGetProperty("message", out var messageElement)
                        && messageElement.ValueKind == JsonValueKind.Object)
                    {
                        if (messageElement.TryGetProperty("thinking", out var thinkingElement)
                            && thinkingElement.ValueKind == JsonValueKind.String)
                        {
                            var thinking = thinkingElement.GetString();
                            if (!string.IsNullOrEmpty(thinking))
                            {
                                yield return ChatStreamEvent.Reasoning(thinking);
                            }
                        }

                        if (messageElement.TryGetProperty("content", out var contentElement)
                            && contentElement.ValueKind == JsonValueKind.String)
                        {
                            var text = contentElement.GetString();
                            if (!string.IsNullOrEmpty(text))
                            {
                                if (inlineParser is null)
                                {
                                    yield return ChatStreamEvent.Delta(text);
                                }
                                else
                                {
                                    inlineParser.Append(text);
                                    var readyText = inlineParser.TakeText();
                                    if (readyText.Length > 0)
                                    {
                                        yield return ChatStreamEvent.Delta(readyText);
                                    }
                                }
                            }
                        }

                        // Ollama native tool calling: message.tool_calls[].function.{name, arguments}. Arguments are
                        // normally a JSON object (not a string as in OpenAI), so they are normalized to JSON text.
                        if (messageElement.TryGetProperty("tool_calls", out var toolCallsElement)
                            && toolCallsElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var callElement in toolCallsElement.EnumerateArray())
                            {
                                if (callElement.ValueKind != JsonValueKind.Object
                                    || !callElement.TryGetProperty("function", out var functionElement)
                                    || functionElement.ValueKind != JsonValueKind.Object
                                    || !functionElement.TryGetProperty("name", out var nameElement)
                                    || nameElement.ValueKind != JsonValueKind.String)
                                {
                                    continue;
                                }

                                var name = nameElement.GetString();
                                if (string.IsNullOrWhiteSpace(name))
                                {
                                    continue;
                                }

                                var id = callElement.TryGetProperty("id", out var idElement)
                                    && idElement.ValueKind == JsonValueKind.String
                                    && !string.IsNullOrWhiteSpace(idElement.GetString())
                                        ? idElement.GetString()!
                                        : $"ollama_call_{toolCallIndex}_{Interlocked.Increment(ref _globalNextCallId) - 1}";
                                toolCallIndex++;

                                var argumentsJson = "{}";
                                if (functionElement.TryGetProperty("arguments", out var argumentsElement))
                                {
                                    argumentsJson = argumentsElement.ValueKind switch
                                    {
                                        JsonValueKind.String => string.IsNullOrWhiteSpace(argumentsElement.GetString())
                                            ? "{}"
                                            : argumentsElement.GetString()!,
                                        JsonValueKind.Null or JsonValueKind.Undefined => "{}",
                                        _ => argumentsElement.GetRawText(),
                                    };
                                }

                                _logger.LogDebug(
                                    "{Label} returned tool call {ToolName} ({ToolCallId}) for model {ModelId}.",
                                    Label,
                                    name,
                                    id,
                                    request.ModelId);
                                hasStructuredToolCalls = true;
                                yield return ChatStreamEvent.ForToolCall(new ToolCall(id, name.Trim(), argumentsJson));
                            }
                        }
                    }

                    if (root.TryGetProperty("done", out var doneElement) && doneElement.ValueKind == JsonValueKind.True)
                    {
                        var finishReason = root.TryGetProperty("done_reason", out var reasonElement)
                            && reasonElement.ValueKind == JsonValueKind.String
                                ? reasonElement.GetString()
                                : null;

                        _logger.LogDebug(
                            "{Label} finished model {ModelId}. Finish reason: {FinishReason}.",
                            Label,
                            request.ModelId,
                            finishReason ?? "(none)");

                        if (inlineParser is not null)
                        {
                            inlineParser.Complete();
                            var remainingText = inlineParser.TakeText();
                            if (remainingText.Length > 0)
                            {
                                yield return ChatStreamEvent.Delta(remainingText);
                            }

                            var inlineToolCalls = inlineParser.TakeCalls();
                            if (!hasStructuredToolCalls)
                            {
                                foreach (var inlineCall in inlineToolCalls)
                                {
                                    _logger.LogInformation(
                                        "{Label} returned tool call {ToolName} ({ToolCallId}) as text markup for model {ModelId}; recovered it from the assistant text.",
                                        Label,
                                        inlineCall.Name,
                                        inlineCall.Id,
                                        request.ModelId);
                                    yield return ChatStreamEvent.ForToolCall(inlineCall);
                                }
                            }
                        }

                        yield return ChatStreamEvent.Completed(
                            finishReason,
                            ProviderHttp.TryGetInt(root, "prompt_eval_count"),
                            ProviderHttp.TryGetInt(root, "eval_count"),
                            root.TryGetProperty("eval_duration", out var duration) && duration.TryGetInt64(out var nanoseconds) && nanoseconds > 0
                                ? TimeSpan.FromTicks(nanoseconds / 100)
                                : null,
                            root.TryGetProperty("prompt_eval_duration", out var promptDurationElement)
                                && promptDurationElement.TryGetInt64(out var promptNanoseconds)
                                && promptNanoseconds > 0
                                    ? TimeSpan.FromTicks(promptNanoseconds / 100)
                                    : null);
                        completed = true;
                        break;
                    }
                }

                if (!completed)
                {
                    if (inlineParser is not null)
                    {
                        inlineParser.Complete();
                        var remainingText = inlineParser.TakeText();
                        if (remainingText.Length > 0)
                        {
                            yield return ChatStreamEvent.Delta(remainingText);
                        }

                        var inlineToolCalls = inlineParser.TakeCalls();
                        if (!hasStructuredToolCalls)
                        {
                            foreach (var inlineCall in inlineToolCalls)
                            {
                                _logger.LogInformation(
                                    "{Label} returned tool call {ToolName} ({ToolCallId}) as text markup for model {ModelId}; recovered it from the assistant text.",
                                    Label,
                                    inlineCall.Name,
                                    inlineCall.Id,
                                    request.ModelId);
                                yield return ChatStreamEvent.ForToolCall(inlineCall);
                            }
                        }
                    }

                    // Some proxies close the NDJSON stream without sending the final {done:true} record.
                    yield return ChatStreamEvent.Completed();
                }
            }
        }
    }

    private static Dictionary<string, object?> BuildMessage(ChatMessage message)
    {
        var wire = new Dictionary<string, object?>
        {
            ["role"] = message.RoleName,
            ["content"] = message.Content,
        };

        if (message.Role == ChatRole.Assistant && message.ToolCalls is { Count: > 0 } calls)
        {
            // Ollama expects assistant tool calls as {function:{name, arguments:<object>}} without an id.
            wire["tool_calls"] = calls
                .Select(call => new Dictionary<string, object?>
                {
                    ["function"] = new Dictionary<string, object?>
                    {
                        ["name"] = call.Name,
                        ["arguments"] = ProviderHttp.ParseArgumentsObject(call.ArgumentsJson),
                    },
                })
                .ToArray();
        }
        else if (message.Role == ChatRole.Tool && !string.IsNullOrWhiteSpace(message.ToolName))
        {
            // Ollama pairs tool results with the requesting tool by name.
            wire["tool_name"] = message.ToolName;
        }
        else if (message.Role == ChatRole.User && message.Images is { Count: > 0 } images)
        {
            // Ollama takes raw base64 strings (without a data-URI prefix) in the images array.
            wire["images"] = images.Select(image => image.Base64Data.Trim()).ToArray();
        }

        return wire;
    }

    private static Dictionary<string, object?>[] BuildTools(IReadOnlyList<ToolDefinition> tools)
    {
        var result = new List<Dictionary<string, object?>>(tools.Count);
        foreach (var tool in tools)
        {
            result.Add(new Dictionary<string, object?>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = ProviderHttp.ParseSchemaObject(tool, Label),
                },
            });
        }

        return result.ToArray();
    }

    private sealed class OllamaTagsResponse
    {
        public List<OllamaModel>? Models { get; set; }
    }

    private sealed class OllamaModel
    {
        public string? Name { get; set; }

        public string? Model { get; set; }
    }

    private sealed record OllamaModelMetadata(int? ContextWindowTokens, bool? SupportsTools, bool? SupportsVision)
    {
        public static OllamaModelMetadata Empty { get; } = new(null, null, null);
    }
}
