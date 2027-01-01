using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Exceptions;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Infrastructure.Providers;

/// <summary>
/// Adapter for OpenAI-compatible chat completions: GET {baseUrl}/models and streaming SSE from
/// POST {baseUrl}/chat/completions. The base URL is expected to include the API version prefix (normally /v1).
/// </summary>
public sealed class OpenAiCompatibleChatProvider : IChatProvider
{
    private const string Label = "OpenAI-compatible endpoint";

    private static int _globalNextCallId;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<OpenAiCompatibleChatProvider> _logger;

    public OpenAiCompatibleChatProvider(
        IHttpClientFactory httpClientFactory,
        ILogger<OpenAiCompatibleChatProvider> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ProviderKind Kind => ProviderKind.OpenAiCompatible;

    public bool SupportsImages(string modelId, ModelDescriptor? model) =>
        model?.SupportsVision ?? ModelVisionHeuristics.IsLikelyVisionModel(modelId);

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(
        ProviderConfiguration provider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var baseUrl = ProviderHttp.NormalizeBaseUrl(provider, Label);
        using var timeout = ProviderHttp.CreateTimeout(provider, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
        ApplyAuthorization(request, provider);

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

            List<ModelDescriptor> models;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
                models = ParseModels(document.RootElement, provider);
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

            _logger.LogDebug("{Label} at {BaseUrl} reported {ModelCount} model(s).", Label, baseUrl, models.Count);
            return models;
        }
    }

    private static List<ModelDescriptor> ParseModels(JsonElement root, ProviderConfiguration provider)
    {
        var models = new List<ModelDescriptor>();
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return models;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var id = idElement.GetString();
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            int? contextWindow = ProviderHttp.TryGetPositiveInt(
                item,
                "context_length",
                "context_window",
                "context_window_tokens",
                "max_context_length",
                "max_model_len",
                "input_token_limit");

            bool? supportsTools = ProviderHttp.TryGetBool(item, "supports_tools", "supports_function_calling", "function_calling");
            if (supportsTools is null
                && item.TryGetProperty("supported_parameters", out var parameters)
                && parameters.ValueKind == JsonValueKind.Array)
            {
                supportsTools = parameters.EnumerateArray()
                    .Any(value => value.ValueKind == JsonValueKind.String
                        && string.Equals(value.GetString(), "tools", StringComparison.OrdinalIgnoreCase));
            }

            bool? supportsVision = ProviderHttp.TryGetBool(item, "supports_vision", "vision", "supports_image_input");
            if (supportsVision is null
                && item.TryGetProperty("capabilities", out var capabilities)
                && capabilities.ValueKind == JsonValueKind.Object)
            {
                supportsTools ??= ProviderHttp.TryGetBool(capabilities, "tools", "function_calling");
                supportsVision = ProviderHttp.TryGetBool(capabilities, "vision", "images", "image_input");
            }
            if (supportsVision is null
                && item.TryGetProperty("architecture", out var architecture)
                && architecture.ValueKind == JsonValueKind.Object
                && architecture.TryGetProperty("input_modalities", out var modalities)
                && modalities.ValueKind == JsonValueKind.Array)
            {
                supportsVision = modalities.EnumerateArray()
                    .Any(value => value.ValueKind == JsonValueKind.String
                        && string.Equals(value.GetString(), "image", StringComparison.OrdinalIgnoreCase));
            }

            models.Add(new ModelDescriptor(provider.Id, provider.DisplayName, id, id)
            {
                ContextWindowTokens = contextWindow,
                SupportsTools = supportsTools ?? (ModelCapabilityRules.IsKnownNonChatModel(id) ? false : null),
                SupportsVision = supportsVision,
                IsFree = ParseIsFree(item),
            });
        }

        return models;
    }

    private static bool? ParseIsFree(JsonElement model)
    {
        if (!model.TryGetProperty("pricing", out var pricing)
            || pricing.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var prompt = ProviderHttp.TryGetDecimal(pricing, "prompt");
        var completion = ProviderHttp.TryGetDecimal(pricing, "completion");
        if (prompt is { } p && completion is { } c)
        {
            return p == 0m && c == 0m;
        }

        return null;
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
            ["stream_options"] = new { include_usage = true },
        };

        if (IsLocalEndpoint(baseUrl))
        {
            // llama.cpp streams `prompt_progress` snapshots (total/cache/processed/time_ms) when asked, starting with a
            // 0% chunk, so the chat can show real prompt-processing percentage and ETA before the first token. The flag
            // is only sent to local endpoints; a 400 that names it falls back to a request without it below.
            payload["return_progress"] = true;
        }

        if (request.Temperature is { } temperature)
        {
            payload["temperature"] = temperature;
        }

        if (request.MaxOutputTokens is { } maxOutputTokens && maxOutputTokens > 0)
        {
            payload["max_tokens"] = maxOutputTokens;
        }

        var reasoningEffort = AppSettingsDefaults.NormalizeReasoningEffort(provider.ReasoningEffort);
        if (reasoningEffort.Length > 0)
        {
            payload["reasoning_effort"] = string.Equals(reasoningEffort, "off", StringComparison.Ordinal) ? "none" : reasoningEffort;
        }

        if (request.Tools is { Count: > 0 } tools)
        {
            payload["tools"] = BuildTools(tools);
        }

        var client = _httpClientFactory.CreateClient(MOSMOSHttpClients.Provider);

        async Task<HttpResponseMessage> SendRequestAsync()
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, ProviderHttp.JsonOptions), Encoding.UTF8, "application/json"),
            };
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            ApplyAuthorization(httpRequest, provider);
            return await client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }

        HttpResponseMessage response;
        try
        {
            response = await SendRequestAsync().ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest)
            {
                var error = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                var dropStreamOptions = error.Contains("stream_options", StringComparison.OrdinalIgnoreCase)
                    || error.Contains("include_usage", StringComparison.OrdinalIgnoreCase);
                var dropReturnProgress = payload.ContainsKey("return_progress")
                    && error.Contains("return_progress", StringComparison.OrdinalIgnoreCase);
                if (dropStreamOptions || dropReturnProgress)
                {
                    response.Dispose();
                    if (dropStreamOptions)
                    {
                        payload.Remove("stream_options");
                    }

                    if (dropReturnProgress)
                    {
                        payload.Remove("return_progress");
                    }

                    response = await SendRequestAsync().ConfigureAwait(false);
                }
            }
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
                string? finishReason = null;
                int? promptTokens = null;
                int? completionTokens = null;
                // Tool calls arrive as fragments keyed by index: id and function name usually in the first chunk,
                // arguments split across later chunks. Incremental ToolCallDelta events are published as fragments
                // arrive so the UI can show pending calls, then the complete calls are published just before Completed.
                var toolCallBuilders = new SortedDictionary<int, ToolCallBuilder>();
                // Some servers pass tool-call markup through as assistant text instead of structured tool_calls.
                // When tools were offered, recover those blocks so the agent can still execute them.
                var inlineParser = request.Tools is { Count: > 0 } ? new InlineToolCallParser() : null;
                var nonSseBuffer = new StringBuilder();
                string? pendingData = null;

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
                        if (pendingData is not null)
                        {
                            throw new ProviderException(
                                $"{Label} returned an invalid streaming event: {ProviderHttp.Truncate(pendingData, 160)}");
                        }

                        if (nonSseBuffer.Length > 0)
                        {
                            throw new ProviderException(
                                $"{Label} returned an unexpected non-SSE response: {ProviderHttp.Truncate(nonSseBuffer.ToString(), 200)}");
                        }

                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':'))
                    {
                        continue;
                    }

                    // Restart the deadline per event so long local generation is not cut off by the initial request timeout.
                    timeout.CancelAfter(TimeSpan.FromSeconds(provider.TimeoutSeconds));

                    if (line.StartsWith("event:", StringComparison.Ordinal)
                        || line.StartsWith("id:", StringComparison.Ordinal)
                        || line.StartsWith("retry:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        // A few compatible servers answer a streaming request with a plain JSON error object and
                        // HTTP 200. Surface it instead of silently completing with no text. Pretty-printed
                        // JSON spans lines, so accumulate until it parses; never let JsonException escape.
                        var trimmed = line.TrimStart();
                        if (trimmed.StartsWith('{') || nonSseBuffer.Length > 0)
                        {
                            nonSseBuffer.Append(line).Append('\n');
                            if (nonSseBuffer.Length > 65536)
                            {
                                throw new ProviderException(
                                    $"{Label} returned an unexpected non-SSE response: {ProviderHttp.Truncate(nonSseBuffer.ToString(), 200)}");
                            }

                            JsonDocument nonSseDocument;
                            try
                            {
                                nonSseDocument = JsonDocument.Parse(nonSseBuffer.ToString());
                            }
                            catch (JsonException)
                            {
                                continue;
                            }

                            using (nonSseDocument)
                            {
                                var buffered = nonSseBuffer.ToString().Trim();
                                var nonSseError = ProviderHttp.TryGetErrorMessage(nonSseDocument.RootElement);
                                throw new ProviderException(
                                    nonSseError is null
                                        ? $"{Label} returned an unexpected non-SSE response: {ProviderHttp.Truncate(buffered, 200)}"
                                        : $"{Label} error: {nonSseError}");
                            }
                        }

                        continue;
                    }

                    var data = line["data:".Length..].Trim();
                    if (data.Length == 0)
                    {
                        continue;
                    }

                    if (data == "[DONE]")
                    {
                        if (pendingData is not null)
                        {
                            throw new ProviderException(
                                $"{Label} returned an invalid streaming event: {ProviderHttp.Truncate(pendingData, 160)}");
                        }

                        break;
                    }

                    // SSE allows an event's JSON to span multiple data: lines; buffer until it parses.
                    var combinedData = pendingData is null ? data : pendingData + "\n" + data;
                    try
                    {
                        using var probe = JsonDocument.Parse(combinedData);
                    }
                    catch (JsonException)
                    {
                        if (combinedData.Length > 65536)
                        {
                            throw new ProviderException(
                                $"{Label} returned an invalid streaming event: {ProviderHttp.Truncate(combinedData, 160)}");
                        }

                        pendingData = combinedData;
                        continue;
                    }

                    pendingData = null;
                    data = combinedData;

                    using var document = ProviderHttp.ParseEvent(data, Label);
                    var root = document.RootElement;

                    var error = ProviderHttp.TryGetErrorMessage(root);
                    if (!string.IsNullOrEmpty(error))
                    {
                        throw new ProviderException($"{Label} error: {error}");
                    }

                    if (root.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
                    {
                        promptTokens = ProviderHttp.TryGetInt(usageElement, "prompt_tokens") ?? promptTokens;
                        completionTokens = ProviderHttp.TryGetInt(usageElement, "completion_tokens") ?? completionTokens;
                    }

                    // llama.cpp prompt-processing progress (enabled by return_progress above). Values mirror its web
                    // UI: total prompt tokens, cached prefix, tokens processed so far, and elapsed prompt time.
                    if (root.TryGetProperty("prompt_progress", out var progressElement)
                        && progressElement.ValueKind == JsonValueKind.Object)
                    {
                        var total = ProviderHttp.TryGetInt(progressElement, "total") ?? 0;
                        if (total > 0)
                        {
                            var cachedProgress = Math.Max(0, ProviderHttp.TryGetInt(progressElement, "cache") ?? 0);
                            var processedProgress = Math.Max(0, ProviderHttp.TryGetInt(progressElement, "processed") ?? 0);
                            var elapsedMs = Math.Max(0, ProviderHttp.TryGetInt(progressElement, "time_ms") ?? 0);
                            yield return ChatStreamEvent.ForPromptProgress(
                                total,
                                cachedProgress,
                                processedProgress,
                                TimeSpan.FromMilliseconds(elapsedMs));
                        }
                    }

                    if (root.TryGetProperty("choices", out var choicesElement)
                        && choicesElement.ValueKind == JsonValueKind.Array
                        && choicesElement.GetArrayLength() > 0)
                    {
                        var choice = choicesElement[0];
                        if (choice.ValueKind == JsonValueKind.Object)
                        {
                            if (choice.TryGetProperty("finish_reason", out var finishElement)
                                && finishElement.ValueKind == JsonValueKind.String)
                            {
                                finishReason = finishElement.GetString();
                            }

                            if (choice.TryGetProperty("delta", out var deltaElement)
                                && deltaElement.ValueKind == JsonValueKind.Object)
                            {
                                var deltaReasoning = GetReasoningText(deltaElement);
                                if (!string.IsNullOrEmpty(deltaReasoning))
                                {
                                    yield return ChatStreamEvent.Reasoning(deltaReasoning);
                                }

                                if (deltaElement.TryGetProperty("content", out var contentElement)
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

                                if (deltaElement.TryGetProperty("tool_calls", out var deltaToolCalls)
                                    && deltaToolCalls.ValueKind == JsonValueKind.Array)
                                {
                                    var toolCallDeltas = new List<ChatStreamEvent>();
                                    AccumulateToolCalls(deltaToolCalls, toolCallBuilders, isDelta: true, toolCallDeltas);
                                    foreach (var toolCallDelta in toolCallDeltas)
                                    {
                                        yield return toolCallDelta;
                                    }
                                }

                                // Legacy OpenAI function_call shape, normalized into the same builder.
                                if (deltaElement.TryGetProperty("function_call", out var legacyFunctionCall)
                                    && legacyFunctionCall.ValueKind == JsonValueKind.Object)
                                {
                                    AccumulateLegacyFunctionCall(legacyFunctionCall, toolCallBuilders);
                                }
                            }

                            // Some compatible servers ignore stream=true and send one complete message per response.
                            if (choice.TryGetProperty("message", out var messageElement)
                                && messageElement.ValueKind == JsonValueKind.Object)
                            {
                                var messageReasoning = GetReasoningText(messageElement);
                                if (!string.IsNullOrEmpty(messageReasoning))
                                {
                                    yield return ChatStreamEvent.Reasoning(messageReasoning);
                                }

                                if (messageElement.TryGetProperty("content", out var messageContent)
                                    && messageContent.ValueKind == JsonValueKind.String)
                                {
                                    var text = messageContent.GetString();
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

                                if (messageElement.TryGetProperty("tool_calls", out var messageToolCalls)
                                    && messageToolCalls.ValueKind == JsonValueKind.Array)
                                {
                                    AccumulateToolCalls(messageToolCalls, toolCallBuilders, isDelta: false);
                                }

                                if (messageElement.TryGetProperty("function_call", out var messageFunctionCall)
                                    && messageFunctionCall.ValueKind == JsonValueKind.Object)
                                {
                                    AccumulateLegacyFunctionCall(messageFunctionCall, toolCallBuilders);
                                }
                            }
                        }
                    }
                }

                var inlineToolCalls = new List<ToolCall>();
                if (inlineParser is not null)
                {
                    inlineParser.Complete();
                    var remainingText = inlineParser.TakeText();
                    if (remainingText.Length > 0)
                    {
                        yield return ChatStreamEvent.Delta(remainingText);
                    }

                    inlineToolCalls.AddRange(inlineParser.TakeCalls());
                }

                var structuredToolCalls = BuildToolCalls(toolCallBuilders).ToArray();
                if (structuredToolCalls.Length > 0)
                {
                    foreach (var toolCall in structuredToolCalls)
                    {
                        _logger.LogDebug(
                            "{Label} returned tool call {ToolName} ({ToolCallId}) for model {ModelId}.",
                            Label,
                            toolCall.Name,
                            toolCall.Id,
                            request.ModelId);
                        yield return ChatStreamEvent.ForToolCall(toolCall);
                    }
                }
                else
                {
                    foreach (var toolCall in inlineToolCalls)
                    {
                        _logger.LogInformation(
                            "{Label} returned tool call {ToolName} ({ToolCallId}) as text markup for model {ModelId}; recovered it from the assistant text.",
                            Label,
                            toolCall.Name,
                            toolCall.Id,
                            request.ModelId);
                        yield return ChatStreamEvent.ForToolCall(toolCall);
                    }
                }

                _logger.LogDebug(
                    "{Label} finished model {ModelId}. Finish reason: {FinishReason}.",
                    Label,
                    request.ModelId,
                    finishReason ?? "(none)");

                yield return ChatStreamEvent.Completed(finishReason, promptTokens, completionTokens);
            }
        }
    }

    /// <summary>
    /// True for endpoints that run on this machine or the local network, where llama.cpp-specific request options
    /// such as <c>return_progress</c> are safe to offer.
    /// </summary>
    private static bool IsLocalEndpoint(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.IsLoopback)
        {
            return true;
        }

        var host = uri.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!System.Net.IPAddress.TryParse(host, out var address))
        {
            return false;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 10
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31);
        }

        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal;
    }

    /// <summary>
    /// Reads provider-specific reasoning text from a delta or complete message object. Supports the common
    /// <c>reasoning_content</c> string and the <c>reasoning</c> string used by some compatible servers.
    /// </summary>
    private static string? GetReasoningText(JsonElement element)
    {
        foreach (var propertyName in new[] { "reasoning_content", "reasoning" })
        {
            if (element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrEmpty(text))
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static Dictionary<string, object?> BuildMessage(ChatMessage message)
    {
        object content = message.Content;
        if (message.Role == ChatRole.User && message.Images is { Count: > 0 } images)
        {
            // OpenAI-compatible vision models take content parts: text plus data-URI image_url entries.
            var parts = new List<Dictionary<string, object?>>(images.Count + 1);
            if (!string.IsNullOrEmpty(message.Content))
            {
                parts.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = message.Content });
            }

            foreach (var image in images)
            {
                parts.Add(new Dictionary<string, object?>
                {
                    ["type"] = "image_url",
                    ["image_url"] = new Dictionary<string, object?>
                    {
                        ["url"] = $"data:{image.MediaType.Trim()};base64,{image.Base64Data.Trim()}",
                    },
                });
            }

            content = parts.ToArray();
        }

        var wire = new Dictionary<string, object?>
        {
            ["role"] = message.RoleName,
            ["content"] = content,
        };

        if (message.Role == ChatRole.Assistant && message.ToolCalls is { Count: > 0 } calls)
        {
            // OpenAI-compatible protocols expect function.arguments as a JSON string and require an id per call.
            wire["tool_calls"] = calls
                .Select(call => new Dictionary<string, object?>
                {
                    ["id"] = string.IsNullOrWhiteSpace(call.Id) ? $"call_{Guid.NewGuid():N}" : call.Id,
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object?>
                    {
                        ["name"] = call.Name,
                        ["arguments"] = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson,
                    },
                })
                .ToArray();
        }
        else if (message.Role == ChatRole.Tool)
        {
            if (!string.IsNullOrWhiteSpace(message.ToolCallId))
            {
                wire["tool_call_id"] = message.ToolCallId;
            }

            if (!string.IsNullOrWhiteSpace(message.ToolName))
            {
                wire["name"] = message.ToolName;
            }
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

    private static void AccumulateToolCalls(
        JsonElement array,
        SortedDictionary<int, ToolCallBuilder> builders,
        bool isDelta,
        List<ChatStreamEvent>? progress = null)
    {
        var position = 0;
        foreach (var element in array.EnumerateArray())
        {
            var index = position;
            if (isDelta
                && element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("index", out var indexElement)
                && indexElement.ValueKind == JsonValueKind.Number
                && indexElement.TryGetInt32(out var explicitIndex))
            {
                index = explicitIndex;
            }

            position++;

            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!builders.TryGetValue(index, out var builder))
            {
                builder = new ToolCallBuilder();
                builders[index] = builder;
            }

            var changed = false;
            if (element.TryGetProperty("id", out var idElement)
                && idElement.ValueKind == JsonValueKind.String)
            {
                var id = idElement.GetString();
                // Keep a synthetic id once it has been streamed so the pending UI row and the final call share a key.
                if (!string.IsNullOrWhiteSpace(id) && !builder.SyntheticId)
                {
                    builder.Id = id;
                    changed = true;
                }
            }

            if (!element.TryGetProperty("function", out var functionElement)
                || functionElement.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (functionElement.TryGetProperty("name", out var nameElement)
                && nameElement.ValueKind == JsonValueKind.String)
            {
                var name = nameElement.GetString();
                if (!string.IsNullOrEmpty(name))
                {
                    if (isDelta)
                    {
                        builder.Name.Append(name);
                    }
                    else
                    {
                        builder.Name.Clear().Append(name);
                    }

                    changed = true;
                }
            }

            var argumentFragment = string.Empty;
            if (functionElement.TryGetProperty("arguments", out var argumentsElement))
            {
                if (argumentsElement.ValueKind == JsonValueKind.String)
                {
                    var fragment = argumentsElement.GetString();
                    if (!string.IsNullOrEmpty(fragment))
                    {
                        builder.Arguments.Append(fragment);
                        argumentFragment = fragment;
                        changed = true;
                    }
                }
                else if (argumentsElement.ValueKind == JsonValueKind.Object)
                {
                    // A few compatible servers send an object instead of the string required by OpenAI.
                    var raw = argumentsElement.GetRawText();
                    builder.Arguments.Append(raw);
                    argumentFragment = raw;
                    changed = true;
                }
            }

            if (progress is null || !isDelta || !changed)
            {
                continue;
            }

            var streamedName = builder.Name.ToString().Trim();
            if (streamedName.Length == 0)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(builder.Id))
            {
                builder.Id = $"openai_call_{index}_{Interlocked.Increment(ref _globalNextCallId) - 1}";
                builder.SyntheticId = true;
            }

            progress.Add(ChatStreamEvent.ToolCallDelta(builder.Id, streamedName, argumentFragment));
        }
    }

    private static void AccumulateLegacyFunctionCall(JsonElement functionCall, SortedDictionary<int, ToolCallBuilder> builders)
    {
        if (!builders.TryGetValue(0, out var builder))
        {
            builder = new ToolCallBuilder();
            builders[0] = builder;
        }

        if (functionCall.TryGetProperty("name", out var nameElement)
            && nameElement.ValueKind == JsonValueKind.String)
        {
            builder.Name.Append(nameElement.GetString());
        }

        if (functionCall.TryGetProperty("arguments", out var argumentsElement)
            && argumentsElement.ValueKind == JsonValueKind.String)
        {
            builder.Arguments.Append(argumentsElement.GetString());
        }
    }

    private static IEnumerable<ToolCall> BuildToolCalls(SortedDictionary<int, ToolCallBuilder> builders)
    {
        foreach (var (index, builder) in builders)
        {
            var name = builder.Name.ToString().Trim();
            if (name.Length == 0)
            {
                continue;
            }

            var id = string.IsNullOrWhiteSpace(builder.Id)
                ? $"openai_call_{index}_{Interlocked.Increment(ref _globalNextCallId) - 1}"
                : builder.Id!;
            var arguments = builder.Arguments.Length == 0 ? "{}" : builder.Arguments.ToString();
            yield return new ToolCall(id, name, arguments);
        }
    }

    private sealed class ToolCallBuilder
    {
        public string? Id { get; set; }

        /// <summary>True when <see cref="Id"/> was generated locally because no provider id had arrived yet.</summary>
        public bool SyntheticId { get; set; }

        public StringBuilder Name { get; } = new();

        public StringBuilder Arguments { get; } = new();
    }

    private static void ApplyAuthorization(HttpRequestMessage request, ProviderConfiguration provider)
    {
        var apiKey = provider.ApiKey?.Trim();
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
    }

}
