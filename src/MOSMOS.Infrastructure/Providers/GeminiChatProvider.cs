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
/// Native Google Gemini API adapter: GET /models and streaming SSE from POST /models/{model}:streamGenerateContent.
/// The base URL is expected to include the API version prefix (normally /v1beta).
/// </summary>
public sealed class GeminiChatProvider : IChatProvider
{
    private const string Label = "Gemini";
    private static int _globalNextCallId;
    private const int DefaultMaxOutputTokens = 4096;
    private const int DefaultContextWindow = 1_000_000;

    private static readonly HashSet<string> AllowedSchemaKeywords = new(StringComparer.Ordinal)
    {
        "type", "format", "description", "nullable", "enum", "items", "properties", "required",
        "minItems", "maxItems", "minimum", "maximum", "minLength", "maxLength", "pattern",
        "anyOf", "propertyOrdering",
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GeminiChatProvider> _logger;

    public GeminiChatProvider(IHttpClientFactory httpClientFactory, ILogger<GeminiChatProvider> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ProviderKind Kind => ProviderKind.Gemini;

    public bool SupportsImages(string modelId, ModelDescriptor? model) =>
        model?.SupportsVision ?? IsLikelyVisionModel(modelId);

    private static bool IsLikelyVisionModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var normalized = modelId.Trim().ToLowerInvariant();
        if (normalized.StartsWith("models/", StringComparison.Ordinal))
        {
            normalized = normalized["models/".Length..];
        }

        if (normalized.Contains("embedding", StringComparison.Ordinal)
            || normalized.Contains("aqa", StringComparison.Ordinal)
            || normalized.Contains("imagen", StringComparison.Ordinal)
            || normalized.Contains("veo", StringComparison.Ordinal)
            || normalized.Contains("text-", StringComparison.Ordinal))
        {
            return false;
        }

        return normalized.Contains("gemini", StringComparison.Ordinal)
            || normalized.Contains("gemma-3", StringComparison.Ordinal)
            || normalized.Contains("gemma3", StringComparison.Ordinal)
            || normalized.Contains("learnlm", StringComparison.Ordinal);
    }

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(
        ProviderConfiguration provider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var baseUrl = ProviderHttp.NormalizeBaseUrl(provider, Label);
        using var timeout = ProviderHttp.CreateTimeout(provider, cancellationToken);
        var client = _httpClientFactory.CreateClient(MOSMOSHttpClients.Provider);
        var models = new List<ModelDescriptor>();
        string? pageToken = null;

        for (var page = 0; page < 10; page++)
        {
            var url = $"{baseUrl}/models?pageSize=1000";
            if (!string.IsNullOrEmpty(pageToken))
            {
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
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

                    if (root.TryGetProperty("models", out var data) && data.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in data.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object
                                || !item.TryGetProperty("name", out var nameElement)
                                || nameElement.ValueKind != JsonValueKind.String)
                            {
                                continue;
                            }

                            var rawName = nameElement.GetString();
                            if (string.IsNullOrWhiteSpace(rawName))
                            {
                                continue;
                            }

                            var id = rawName.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                                ? rawName["models/".Length..]
                                : rawName;
                            if (string.IsNullOrWhiteSpace(id))
                            {
                                continue;
                            }

                            var methods = GetStringArray(item, "supportedGenerationMethods");
                            if (methods.Count > 0
                                && !methods.Contains("generateContent", StringComparer.OrdinalIgnoreCase)
                                && !methods.Contains("streamGenerateContent", StringComparer.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            models.Add(new ModelDescriptor(provider.Id, provider.DisplayName, id, id)
                            {
                                ContextWindowTokens = ProviderHttp.TryGetPositiveInt(item, "inputTokenLimit", "contextWindow", "contextLength")
                                    ?? GuessContextWindow(id),
                                SupportsTools = ProviderHttp.TryGetBool(item, "supportsTools", "supports_tools")
                                    ?? ModelCapabilityRules.IsToolCapableChatModel(id),
                                SupportsVision = ProviderHttp.TryGetBool(item, "supportsVision", "supports_vision") ?? IsLikelyVisionModel(id),
                            });
                        }
                    }

                    pageToken = root.TryGetProperty("nextPageToken", out var nextElement) && nextElement.ValueKind == JsonValueKind.String
                        ? nextElement.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(pageToken))
                    {
                        break;
                    }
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
        var modelId = NormalizeModelId(request.ModelId);
        var url = $"{baseUrl}/models/{Uri.EscapeDataString(modelId)}:streamGenerateContent?alt=sse";
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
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
                var structuredToolCallCount = 0;
                var toolCallIndex = 0;
                string? finishReason = null;
                int? promptTokens = null;
                int? completionTokens = null;
                var emittedText = false;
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

                    string data;
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        data = line["data:".Length..].Trim();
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
                    }
                    else
                    {
                        var trimmed = line.TrimStart();
                        if (!trimmed.StartsWith('{') && pendingData is null)
                        {
                            continue;
                        }

                        data = trimmed;
                    }

                    // SSE/plain-JSON events may span lines; buffer until the JSON parses.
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

                    timeout.CancelAfter(TimeSpan.FromSeconds(provider.TimeoutSeconds));
                    using var document = ProviderHttp.ParseEvent(data, Label);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind != JsonValueKind.Null)
                    {
                        throw BuildStreamError(root);
                    }

                    if (root.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        promptTokens = ProviderHttp.TryGetInt(usage, "promptTokenCount") ?? promptTokens;
                        var candidateTokens = ProviderHttp.TryGetInt(usage, "candidatesTokenCount");
                        var thoughtTokens = ProviderHttp.TryGetInt(usage, "thoughtsTokenCount");
                        if (candidateTokens is not null || thoughtTokens is not null)
                        {
                            completionTokens = (candidateTokens ?? 0) + (thoughtTokens ?? 0);
                        }
                    }

                    if (!root.TryGetProperty("candidates", out var candidates)
                        || candidates.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var candidate in candidates.EnumerateArray())
                    {
                        if (candidate.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (candidate.TryGetProperty("finishReason", out var finishElement)
                            && finishElement.ValueKind == JsonValueKind.String)
                        {
                            finishReason = finishElement.GetString();
                        }

                        if (!candidate.TryGetProperty("content", out var content)
                            || content.ValueKind != JsonValueKind.Object
                            || !content.TryGetProperty("parts", out var parts)
                            || parts.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var part in parts.EnumerateArray())
                        {
                            if (part.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }

                            if (part.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String)
                            {
                                var text = textElement.GetString();
                                if (!string.IsNullOrEmpty(text))
                                {
                                    var isThought = part.TryGetProperty("thought", out var thoughtElement)
                                        && thoughtElement.ValueKind == JsonValueKind.True;
                                    if (isThought)
                                    {
                                        yield return ChatStreamEvent.Reasoning(text);
                                    }
                                    else if (inlineParser is null)
                                    {
                                        emittedText = true;
                                        yield return ChatStreamEvent.Delta(text);
                                    }
                                    else
                                    {
                                        inlineParser.Append(text);
                                        var readyText = inlineParser.TakeText();
                                        if (readyText.Length > 0)
                                        {
                                            emittedText = true;
                                            yield return ChatStreamEvent.Delta(readyText);
                                        }
                                    }
                                }
                            }

                            if (part.TryGetProperty("functionCall", out var functionCall)
                                && functionCall.ValueKind == JsonValueKind.Object
                                && functionCall.TryGetProperty("name", out var nameElement)
                                && nameElement.ValueKind == JsonValueKind.String)
                            {
                                var name = nameElement.GetString();
                                if (string.IsNullOrWhiteSpace(name))
                                {
                                    continue;
                                }

                                var argumentsJson = functionCall.TryGetProperty("args", out var args)
                                    && args.ValueKind == JsonValueKind.Object
                                        ? args.GetRawText()
                                        : "{}";
                                var thoughtSignature = part.TryGetProperty("thoughtSignature", out var signatureElement)
                                    && signatureElement.ValueKind == JsonValueKind.String
                                        ? signatureElement.GetString()
                                        : null;
                                var id = $"gemini_call_{toolCallIndex}_{Interlocked.Increment(ref _globalNextCallId) - 1}";
                                toolCallIndex++;
                                structuredToolCallCount++;
                                _logger.LogDebug(
                                    "{Label} returned tool call {ToolName} ({ToolCallId}) for model {ModelId}.",
                                    Label,
                                    name,
                                    id,
                                    request.ModelId);
                                yield return ChatStreamEvent.ForToolCall(new ToolCall(id, name.Trim(), argumentsJson)
                                {
                                    ThoughtSignature = string.IsNullOrWhiteSpace(thoughtSignature) ? null : thoughtSignature,
                                });
                            }
                        }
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

    private static Dictionary<string, object?> BuildPayload(ChatRequest request)
    {
        var payload = new Dictionary<string, object?>();

        var systemParts = new List<Dictionary<string, object?>>();
        var contents = new List<Dictionary<string, object?>>();
        var partLists = new List<List<Dictionary<string, object?>>>();
        foreach (var message in request.Messages)
        {
            if (message.Role == ChatRole.System)
            {
                if (!string.IsNullOrEmpty(message.Content))
                {
                    systemParts.Add(new Dictionary<string, object?> { ["text"] = message.Content });
                }

                continue;
            }

            var role = message.Role == ChatRole.Assistant ? "model" : "user";
            var parts = BuildParts(message);
            if (parts.Count == 0)
            {
                continue;
            }

            if (contents.Count > 0 && string.Equals(contents[^1]["role"] as string, role, StringComparison.Ordinal))
            {
                partLists[^1].AddRange(parts);
            }
            else
            {
                contents.Add(new Dictionary<string, object?> { ["role"] = role, ["parts"] = new List<Dictionary<string, object?>>() });
                partLists.Add(new List<Dictionary<string, object?>>());
                partLists[^1].AddRange(parts);
            }
        }

        if (contents.Count == 0)
        {
            throw new ProviderException($"{Label} requests must include at least one user or assistant message.");
        }

        for (var i = 0; i < contents.Count; i++)
        {
            contents[i]["parts"] = partLists[i];
        }

        payload["contents"] = contents;
        if (systemParts.Count > 0)
        {
            payload["systemInstruction"] = new Dictionary<string, object?> { ["parts"] = systemParts };
        }

        var generationConfig = new Dictionary<string, object?>();
        if (request.Temperature is { } temperature)
        {
            generationConfig["temperature"] = temperature;
        }

        if (request.MaxOutputTokens is > 0)
        {
            generationConfig["maxOutputTokens"] = request.MaxOutputTokens.Value;
        }

        if (generationConfig.Count > 0)
        {
            payload["generationConfig"] = generationConfig;
        }

        if (request.Tools is { Count: > 0 } tools)
        {
            var declarations = new List<Dictionary<string, object?>>(tools.Count);
            foreach (var tool in tools)
            {
                declarations.Add(new Dictionary<string, object?>
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = ParseSchemaObject(tool),
                });
            }

            payload["tools"] = new[] { new Dictionary<string, object?> { ["functionDeclarations"] = declarations } };
        }

        return payload;
    }

    private static List<Dictionary<string, object?>> BuildParts(ChatMessage message)
    {
        var parts = new List<Dictionary<string, object?>>();
        if (message.Role == ChatRole.Tool)
        {
            object response;
            var content = message.Content ?? string.Empty;
            try
            {
                using var parsed = JsonDocument.Parse(content);
                response = parsed.RootElement.ValueKind == JsonValueKind.Object
                    ? parsed.RootElement.Clone()
                    : new Dictionary<string, object?> { ["result"] = content };
            }
            catch (JsonException)
            {
                response = new Dictionary<string, object?> { ["result"] = content };
            }

            parts.Add(new Dictionary<string, object?>
            {
                ["functionResponse"] = new Dictionary<string, object?>
                {
                    ["name"] = string.IsNullOrWhiteSpace(message.ToolName) ? "tool" : message.ToolName,
                    ["response"] = response,
                },
            });
            return parts;
        }

        if (message.Role == ChatRole.User && message.Images is { Count: > 0 } images)
        {
            foreach (var image in images)
            {
                parts.Add(new Dictionary<string, object?>
                {
                    ["inlineData"] = new Dictionary<string, object?>
                    {
                        ["mimeType"] = image.MediaType.Trim(),
                        ["data"] = image.Base64Data.Trim(),
                    },
                });
            }
        }

        if (!string.IsNullOrEmpty(message.Content))
        {
            parts.Add(new Dictionary<string, object?> { ["text"] = message.Content });
        }

        if (message.Role == ChatRole.Assistant && message.ToolCalls is { Count: > 0 } calls)
        {
            foreach (var call in calls)
            {
                var callPart = new Dictionary<string, object?>
                {
                    ["functionCall"] = new Dictionary<string, object?>
                    {
                        ["name"] = call.Name,
                        ["args"] = ProviderHttp.ParseArgumentsObject(call.ArgumentsJson),
                    },
                };
                if (!string.IsNullOrWhiteSpace(call.ThoughtSignature))
                {
                    callPart["thoughtSignature"] = call.ThoughtSignature;
                }

                parts.Add(callPart);
            }
        }

        return parts;
    }

    private static object ParseSchemaObject(ToolDefinition tool)
    {
        try
        {
            using var document = JsonDocument.Parse(tool.ParametersSchemaJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return SanitizeSchema(document.RootElement)!;
            }
        }
        catch (JsonException ex)
        {
            throw new ProviderException(
                $"{Label} cannot send tool '{tool.Name}' because its parameter schema is not valid JSON.",
                innerException: ex);
        }

        throw new ProviderException($"{Label} cannot send tool '{tool.Name}' because its parameter schema is not a JSON object.");
    }

    private static object? SanitizeSchema(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var result = new Dictionary<string, object?>();
                foreach (var property in element.EnumerateObject())
                {
                    if (!AllowedSchemaKeywords.Contains(property.Name))
                    {
                        continue;
                    }

                    if (property.Name == "properties" && property.Value.ValueKind == JsonValueKind.Object)
                    {
                        var properties = new Dictionary<string, object?>();
                        foreach (var child in property.Value.EnumerateObject())
                        {
                            properties[child.Name] = SanitizeSchema(child.Value);
                        }

                        result[property.Name] = properties;
                    }
                    else if (property.Name == "items")
                    {
                        result[property.Name] = SanitizeSchema(property.Value);
                    }
                    else if (property.Name == "required" && property.Value.ValueKind == JsonValueKind.Array)
                    {
                        result[property.Name] = property.Value.EnumerateArray()
                            .Where(item => item.ValueKind == JsonValueKind.String)
                            .Select(item => item.GetString())
                            .ToArray();
                    }
                    else if (property.Name == "propertyOrdering" && property.Value.ValueKind == JsonValueKind.Array)
                    {
                        result[property.Name] = property.Value.EnumerateArray()
                            .Where(item => item.ValueKind == JsonValueKind.String)
                            .Select(item => item.GetString())
                            .ToArray();
                    }
                    else
                    {
                        result[property.Name] = SanitizeSchema(property.Value);
                    }
                }

                return result;
            }
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(SanitizeSchema).ToArray();
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                return element.TryGetInt64(out var integer) ? integer : element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }

    private static ProviderException BuildStreamError(JsonElement root)
    {
        int? code = null;
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            code = ProviderHttp.TryGetInt(error, "code");
        }

        var message = ProviderHttp.TryGetErrorMessage(root) ?? "stream error";
        return ProviderRateLimitParser.Enrich(
            new ProviderException(
                $"{Label} error: {message}",
                code,
                isTransient: ProviderException.IsRetryableStatus(code)),
            root.GetRawText());
    }

    private static List<string> GetStringArray(JsonElement parent, string propertyName)
    {
        var values = new List<string>();
        if (parent.TryGetProperty(propertyName, out var element) && element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } value)
                {
                    values.Add(value);
                }
            }
        }

        return values;
    }

    private static string NormalizeModelId(string modelId)
    {
        var trimmed = modelId.Trim();
        return trimmed.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? trimmed["models/".Length..]
            : trimmed;
    }

    private static int? GuessContextWindow(string modelId)
    {
        var normalized = modelId.ToLowerInvariant();
        if (normalized.Contains("gemini-1.0", StringComparison.Ordinal)
            || string.Equals(normalized, "gemini-pro", StringComparison.Ordinal))
        {
            return 32_768;
        }

        return DefaultContextWindow;
    }

    private static void ApplyHeaders(HttpRequestMessage request, ProviderConfiguration provider, string accept)
    {
        var apiKey = provider.ApiKey?.Trim();
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
    }
}
