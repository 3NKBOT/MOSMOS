using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Exceptions;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Infrastructure.Providers;

/// <summary>
/// Native Anthropic Messages API adapter: GET /v1/models and streaming SSE from POST /v1/messages.
/// Prompt caching is requested with an ephemeral cache breakpoint on the stable system/tool prefix.
/// </summary>
public sealed class AnthropicChatProvider : IChatProvider
{
    private const string Label = "Anthropic";
    private const string ApiVersion = "2023-06-01";
    private const int DefaultMaxTokens = 4096;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AnthropicChatProvider> _logger;

    public AnthropicChatProvider(IHttpClientFactory httpClientFactory, ILogger<AnthropicChatProvider> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ProviderKind Kind => ProviderKind.Anthropic;

    public bool SupportsImages(string modelId, ModelDescriptor? model) =>
        model?.SupportsVision ?? IsLikelyVisionModel(modelId);

    private static bool IsLikelyVisionModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var normalized = modelId.Trim().ToLowerInvariant();
        return normalized.Contains("claude", StringComparison.Ordinal)
            && !normalized.Contains("claude-2", StringComparison.Ordinal)
            && !normalized.Contains("claude-instant", StringComparison.Ordinal);
    }

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(
        ProviderConfiguration provider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var baseUrl = ProviderHttp.NormalizeBaseUrl(provider, Label);
        var apiRoot = ApiRoot(baseUrl);
        using var timeout = ProviderHttp.CreateTimeout(provider, cancellationToken);
        var client = _httpClientFactory.CreateClient(MOSMOSHttpClients.Provider);
        var models = new List<ModelDescriptor>();
        string? afterId = null;

        for (var page = 0; page < 10; page++)
        {
            var url = $"{apiRoot}/models?limit=100";
            if (!string.IsNullOrEmpty(afterId))
            {
                url += $"&after_id={Uri.EscapeDataString(afterId)}";
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyHeaders(request, provider, "application/json");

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
                    var body = await ProviderHttp.ReadErrorBodyAsync(response, timeout, cancellationToken, Label, provider.TimeoutSeconds).ConfigureAwait(false);
                    throw ProviderHttp.HttpFailure(Label, response, body);
                }

                JsonDocument document;
                try
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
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

                using (document)
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        throw new ProviderException($"{Label} returned a model list that could not be parsed.");
                    }

                    if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    {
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

                            models.Add(new ModelDescriptor(provider.Id, provider.DisplayName, id, id)
                            {
                                ContextWindowTokens = ProviderHttp.TryGetPositiveInt(item, "context_window", "context_length", "max_input_tokens")
                                    ?? GuessContextWindow(id),
                                SupportsTools = ProviderHttp.TryGetBool(item, "supports_tools")
                                    ?? !id.Contains("claude-2", StringComparison.OrdinalIgnoreCase),
                                SupportsVision = ProviderHttp.TryGetBool(item, "supports_vision") ?? IsLikelyVisionModel(id),
                            });
                        }
                    }

                    var hasMore = root.TryGetProperty("has_more", out var hasMoreElement)
                        && hasMoreElement.ValueKind == JsonValueKind.True;
                    var lastId = root.TryGetProperty("last_id", out var lastIdElement)
                        && lastIdElement.ValueKind == JsonValueKind.String
                            ? lastIdElement.GetString()
                            : null;
                    if (!hasMore || string.IsNullOrWhiteSpace(lastId) || string.Equals(lastId, afterId, StringComparison.Ordinal))
                    {
                        break;
                    }

                    afterId = lastId;
                }
            }
        }

        _logger.LogDebug("{Label} at {BaseUrl} reported {ModelCount} model(s).", Label, baseUrl, models.Count);
        return models;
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
        var payload = BuildPayload(request);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{ApiRoot(baseUrl)}/messages")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload, ProviderHttp.JsonOptions),
                Encoding.UTF8,
                "application/json"),
        };
        ApplyHeaders(httpRequest, provider, "text/event-stream");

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
                var inlineParser = request.Tools is { Count: > 0 } ? new InlineToolCallParser() : null;
                var toolBlocks = new Dictionary<int, ToolUseBuilder>();
                var structuredToolCallCount = 0;
                var emittedText = false;
                string? finishReason = null;
                int? promptTokens = null;
                int? completionTokens = null;
                var sawMessageStop = false;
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
                        throw ProviderHttp.Interrupted($"The {Label} response stream was interrupted: {ex.Message}", ex);
                    }

                    if (line is null)
                    {
                        if (pendingData is not null)
                        {
                            throw new ProviderException(
                                $"{Label} returned an invalid streaming event: {ProviderHttp.Truncate(pendingData, 160)}");
                        }

                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':'))
                    {
                        continue;
                    }

                    if (line.StartsWith("event:", StringComparison.Ordinal)
                        || line.StartsWith("id:", StringComparison.Ordinal)
                        || line.StartsWith("retry:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    timeout.CancelAfter(TimeSpan.FromSeconds(provider.TimeoutSeconds));
                    var data = line["data:".Length..].Trim();
                    if (data.Length == 0 || data == "[DONE]")
                    {
                        if (data == "[DONE]")
                        {
                            if (pendingData is not null)
                            {
                                throw new ProviderException(
                                    $"{Label} returned an invalid streaming event: {ProviderHttp.Truncate(pendingData, 160)}");
                            }

                            break;
                        }

                        continue;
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
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var eventType = root.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                        ? typeElement.GetString()
                        : null;

                    switch (eventType)
                    {
                        case "message_start":
                            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                            {
                                if (message.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                                {
                                    promptTokens = ReadInputTokens(usage);
                                    completionTokens = ProviderHttp.TryGetInt(usage, "output_tokens") ?? completionTokens;
                                }
                            }
                            break;

                        case "content_block_start":
                        {
                            var index = ProviderHttp.TryGetInt(root, "index") ?? 0;
                            if (!root.TryGetProperty("content_block", out var block) || block.ValueKind != JsonValueKind.Object)
                            {
                                break;
                            }

                            var blockType = block.TryGetProperty("type", out var blockTypeElement) && blockTypeElement.ValueKind == JsonValueKind.String
                                ? blockTypeElement.GetString()
                                : null;
                            if (blockType == "tool_use")
                            {
                                var id = block.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                                    ? idElement.GetString()
                                    : null;
                                var name = block.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                                    ? nameElement.GetString()
                                    : null;
                                var builder = new ToolUseBuilder
                                {
                                    Id = string.IsNullOrWhiteSpace(id) ? $"anthropic_call_{index}" : id!,
                                    Name = name ?? string.Empty,
                                };
                                if (block.TryGetProperty("input", out var inputElement)
                                    && inputElement.ValueKind == JsonValueKind.Object
                                    && inputElement.EnumerateObject().Any())
                                {
                                    builder.Input.Append(inputElement.GetRawText());
                                }

                                toolBlocks[index] = builder;
                                if (!string.IsNullOrWhiteSpace(builder.Name))
                                {
                                    yield return ChatStreamEvent.ToolCallDelta(builder.Id, builder.Name.Trim(), string.Empty);
                                }
                            }
                            else if (blockType == "text"
                                && block.TryGetProperty("text", out var textElement)
                                && textElement.ValueKind == JsonValueKind.String)
                            {
                                var text = textElement.GetString();
                                if (!string.IsNullOrEmpty(text))
                                {
                                    foreach (var streamEvent in ConsumeText(text, inlineParser))
                                    {
                                        emittedText |= streamEvent.Kind == ChatStreamEventKind.TextDelta;
                                        yield return streamEvent;
                                    }
                                }
                            }
                            else if (blockType == "thinking"
                                && block.TryGetProperty("thinking", out var thinkingElement)
                                && thinkingElement.ValueKind == JsonValueKind.String)
                            {
                                var thinking = thinkingElement.GetString();
                                if (!string.IsNullOrEmpty(thinking))
                                {
                                    yield return ChatStreamEvent.Reasoning(thinking);
                                }
                            }
                            break;
                        }

                        case "content_block_delta":
                        {
                            var index = ProviderHttp.TryGetInt(root, "index") ?? 0;
                            if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                            {
                                break;
                            }

                            var deltaType = delta.TryGetProperty("type", out var deltaTypeElement) && deltaTypeElement.ValueKind == JsonValueKind.String
                                ? deltaTypeElement.GetString()
                                : null;
                            if (deltaType == "text_delta"
                                && delta.TryGetProperty("text", out var textElement)
                                && textElement.ValueKind == JsonValueKind.String)
                            {
                                var text = textElement.GetString();
                                if (!string.IsNullOrEmpty(text))
                                {
                                    foreach (var streamEvent in ConsumeText(text, inlineParser))
                                    {
                                        emittedText |= streamEvent.Kind == ChatStreamEventKind.TextDelta;
                                        yield return streamEvent;
                                    }
                                }
                            }
                            else if (deltaType == "thinking_delta"
                                && delta.TryGetProperty("thinking", out var thinkingElement)
                                && thinkingElement.ValueKind == JsonValueKind.String)
                            {
                                var thinking = thinkingElement.GetString();
                                if (!string.IsNullOrEmpty(thinking))
                                {
                                    yield return ChatStreamEvent.Reasoning(thinking);
                                }
                            }
                            else if (deltaType == "input_json_delta"
                                && delta.TryGetProperty("partial_json", out var partialElement)
                                && partialElement.ValueKind == JsonValueKind.String)
                            {
                                var partial = partialElement.GetString();
                                if (!string.IsNullOrEmpty(partial) && toolBlocks.TryGetValue(index, out var builder))
                                {
                                    builder.Input.Append(partial);
                                    if (!string.IsNullOrWhiteSpace(builder.Name))
                                    {
                                        yield return ChatStreamEvent.ToolCallDelta(builder.Id, builder.Name.Trim(), partial);
                                    }
                                }
                            }
                            break;
                        }

                        case "content_block_stop":
                        {
                            var index = ProviderHttp.TryGetInt(root, "index") ?? 0;
                            if (toolBlocks.Remove(index, out var builder) && !string.IsNullOrWhiteSpace(builder.Name))
                            {
                                var argumentsJson = builder.Input.Length == 0 ? "{}" : builder.Input.ToString();
                                _logger.LogDebug(
                                    "{Label} returned tool call {ToolName} ({ToolCallId}) for model {ModelId}.",
                                    Label,
                                    builder.Name,
                                    builder.Id,
                                    request.ModelId);
                                structuredToolCallCount++;
                                yield return ChatStreamEvent.ForToolCall(new ToolCall(builder.Id, builder.Name.Trim(), argumentsJson));
                            }
                            break;
                        }

                        case "message_delta":
                            if (root.TryGetProperty("delta", out var messageDelta) && messageDelta.ValueKind == JsonValueKind.Object
                                && messageDelta.TryGetProperty("stop_reason", out var stopReason)
                                && stopReason.ValueKind == JsonValueKind.String)
                            {
                                finishReason = stopReason.GetString();
                            }

                            if (root.TryGetProperty("usage", out var deltaUsage) && deltaUsage.ValueKind == JsonValueKind.Object)
                            {
                                var input = ReadInputTokens(deltaUsage);
                                if (input is not null)
                                {
                                    promptTokens = input;
                                }

                                completionTokens = ProviderHttp.TryGetInt(deltaUsage, "output_tokens") ?? completionTokens;
                            }
                            break;

                        case "message_stop":
                            sawMessageStop = true;
                            break;

                        case "error":
                            throw BuildStreamError(root);
                    }

                    if (sawMessageStop)
                    {
                        break;
                    }
                }

                if (inlineParser is not null)
                {
                    inlineParser.Complete();
                    var remainingText = inlineParser.TakeText();
                    if (remainingText.Length > 0)
                    {
                        emittedText = true;
                        yield return ChatStreamEvent.Delta(remainingText);
                    }

                    var inlineToolCalls = inlineParser.TakeCalls();
                    if (structuredToolCallCount == 0)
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

                _logger.LogDebug(
                    "{Label} finished model {ModelId}. Finish reason: {FinishReason}, emitted text: {EmittedText}.",
                    Label,
                    request.ModelId,
                    finishReason ?? "(none)",
                    emittedText);

                yield return ChatStreamEvent.Completed(finishReason, promptTokens, completionTokens);
            }
        }
    }

    private static IEnumerable<ChatStreamEvent> ConsumeText(string text, InlineToolCallParser? inlineParser)
    {
        if (inlineParser is null)
        {
            yield return ChatStreamEvent.Delta(text);
            yield break;
        }

        inlineParser.Append(text);
        var readyText = inlineParser.TakeText();
        if (readyText.Length > 0)
        {
            yield return ChatStreamEvent.Delta(readyText);
        }
    }

    private static Dictionary<string, object?> BuildPayload(ChatRequest request)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = request.ModelId,
            ["max_tokens"] = request.MaxOutputTokens is > 0 ? request.MaxOutputTokens.Value : DefaultMaxTokens,
            ["stream"] = true,
        };

        if (request.Temperature is { } temperature)
        {
            payload["temperature"] = temperature;
        }

        var systemBlocks = new List<Dictionary<string, object?>>();
        var wireMessages = new List<Dictionary<string, object?>>();
        foreach (var message in request.Messages)
        {
            if (message.Role == ChatRole.System)
            {
                if (!string.IsNullOrEmpty(message.Content))
                {
                    systemBlocks.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = message.Content });
                }

                continue;
            }

            var role = message.Role == ChatRole.Assistant ? "assistant" : "user";
            var blocks = BuildContentBlocks(message);
            if (blocks.Count == 0)
            {
                continue;
            }

            if (wireMessages.Count > 0 && string.Equals(wireMessages[^1]["role"] as string, role, StringComparison.Ordinal))
            {
                var existing = (List<Dictionary<string, object?>>)wireMessages[^1]["content"]!;
                existing.AddRange(blocks);
            }
            else
            {
                wireMessages.Add(new Dictionary<string, object?>
                {
                    ["role"] = role,
                    ["content"] = blocks,
                });
            }
        }

        if (wireMessages.Count == 0)
        {
            // Anthropic requires at least one message; keep a clear local error instead of an opaque HTTP 400.
            throw new ProviderException($"{Label} requests must include at least one user or assistant message.");
        }

        if (systemBlocks.Count > 0)
        {
            systemBlocks[^1]["cache_control"] = new Dictionary<string, object?> { ["type"] = "ephemeral" };
            payload["system"] = systemBlocks;
        }

        if (request.Tools is { Count: > 0 } tools)
        {
            var wireTools = tools.Select(tool => new Dictionary<string, object?>
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["input_schema"] = ProviderHttp.ParseSchemaObject(tool, Label),
            }).ToList();
            if (systemBlocks.Count == 0)
            {
                // Cache the stable tool definitions even when no system prompt is present.
                wireTools[^1]["cache_control"] = new Dictionary<string, object?> { ["type"] = "ephemeral" };
            }

            payload["tools"] = wireTools;
        }

        payload["messages"] = wireMessages;
        return payload;
    }

    private static List<Dictionary<string, object?>> BuildContentBlocks(ChatMessage message)
    {
        var blocks = new List<Dictionary<string, object?>>();
        if (message.Role == ChatRole.Tool)
        {
            blocks.Add(new Dictionary<string, object?>
            {
                ["type"] = "tool_result",
                ["tool_use_id"] = string.IsNullOrWhiteSpace(message.ToolCallId) ? "unknown_tool_call" : message.ToolCallId,
                ["content"] = message.Content ?? string.Empty,
            });
            return blocks;
        }

        if (message.Role == ChatRole.User && message.Images is { Count: > 0 } images)
        {
            foreach (var image in images)
            {
                blocks.Add(new Dictionary<string, object?>
                {
                    ["type"] = "image",
                    ["source"] = new Dictionary<string, object?>
                    {
                        ["type"] = "base64",
                        ["media_type"] = image.MediaType.Trim(),
                        ["data"] = image.Base64Data.Trim(),
                    },
                });
            }
        }

        if (!string.IsNullOrEmpty(message.Content))
        {
            blocks.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = message.Content });
        }

        if (message.Role == ChatRole.Assistant && message.ToolCalls is { Count: > 0 } calls)
        {
            foreach (var call in calls)
            {
                blocks.Add(new Dictionary<string, object?>
                {
                    ["type"] = "tool_use",
                    ["id"] = string.IsNullOrWhiteSpace(call.Id) ? $"toolu_{Guid.NewGuid():N}" : call.Id,
                    ["name"] = call.Name,
                    ["input"] = ProviderHttp.ParseArgumentsObject(call.ArgumentsJson),
                });
            }
        }

        return blocks;
    }

    private static ProviderException BuildStreamError(JsonElement root)
    {
        var errorType = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                ? type.GetString()
                : null;
        var message = ProviderHttp.TryGetErrorMessage(root) ?? errorType ?? "stream error";
        var transient = errorType is "overloaded_error" or "rate_limit_error" or "api_error" or "timeout_error";
        return new ProviderException($"{Label} error: {message}", isTransient: transient);
    }

    private static int? ReadInputTokens(JsonElement usage)
    {
        long total = 0;
        var seen = false;
        foreach (var name in new[] { "input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" })
        {
            if (ProviderHttp.TryGetInt(usage, name) is { } value)
            {
                if (value > 0)
                {
                    seen = true;
                }

                total += Math.Max(0, value);
            }
        }

        return seen && total is > 0 and <= int.MaxValue ? (int)total : null;
    }

    private static int? GuessContextWindow(string modelId)
    {
        if (modelId.Contains("claude-2", StringComparison.OrdinalIgnoreCase)
            || modelId.Contains("claude-instant", StringComparison.OrdinalIgnoreCase))
        {
            return 100_000;
        }

        return 200_000;
    }

    private static string ApiRoot(string baseUrl) =>
        baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? baseUrl : $"{baseUrl}/v1";

    private static void ApplyHeaders(HttpRequestMessage request, ProviderConfiguration provider, string accept)
    {
        var apiKey = provider.ApiKey?.Trim();
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        }

        request.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
    }

    private sealed class ToolUseBuilder
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public StringBuilder Input { get; } = new();
    }
}
