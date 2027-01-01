using System.Globalization;
using System.Text.Json;
using MOSMOS.Core.Exceptions;
using MOSMOS.Models;

namespace MOSMOS.Infrastructure.Providers;

/// <summary>HTTP and JSON helpers shared by the protocol adapters.</summary>
internal static class ProviderHttp
{
    public const int MaximumErrorBodyLength = 1200;

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string NormalizeBaseUrl(ProviderConfiguration provider, string label)
    {
        var raw = provider.BaseUrl?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ProviderException($"{label} base URL '{raw}' is not a valid absolute http or https URL.");
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ProviderException($"{label} base URL '{raw}' must not contain a query string or fragment.");
        }

        return raw.TrimEnd('/');
    }

    public static CancellationTokenSource CreateTimeout(ProviderConfiguration provider, CancellationToken cancellationToken)
    {
        if (provider.TimeoutSeconds <= 0)
        {
            throw new ProviderException($"TimeoutSeconds for '{provider.DisplayName}' must be a positive number of seconds.");
        }

        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(provider.TimeoutSeconds));
        return timeout;
    }

    public static ProviderException Timeout(string label, int timeoutSeconds) =>
        new($"{label} did not complete the request within {timeoutSeconds} seconds.", isTransient: true)
        {
            IsTimeout = true,
        };

    public static ProviderException NetworkFailure(string label, string baseUrl, HttpRequestException exception) =>
        new($"Could not reach {label} at {baseUrl}: {exception.Message}", innerException: exception, isTransient: true);

    public static ProviderException Interrupted(string message, Exception exception) =>
        new(message, innerException: exception, isTransient: true);

    public static ProviderException HttpFailure(string label, HttpResponseMessage response, string body)
    {
        var statusCode = (int)response.StatusCode;
        TimeSpan? retryAfter = response.Headers.RetryAfter is { } retryAfterHeader
            ? retryAfterHeader.Delta ?? (retryAfterHeader.Date is { } date ? date - DateTimeOffset.UtcNow : null)
            : null;
        return ProviderRateLimitParser.Enrich(
            new ProviderException(
                DescribeHttpFailure(label, response, body),
                statusCode,
                isTransient: ProviderException.IsRetryableStatus(statusCode)),
            body,
            retryAfter);
    }

    public static int? TryGetPositiveInt(JsonElement parent, params string[] propertyNames)
    {
        if (parent.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in propertyNames)
        {
            var value = TryGetInt(parent, name);
            if (value is > 0)
            {
                return value;
            }
        }

        return null;
    }

    public static bool? TryGetBool(JsonElement parent, params string[] propertyNames)
    {
        if (parent.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in propertyNames)
        {
            if (parent.TryGetProperty(name, out var element)
                && element.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return element.GetBoolean();
            }
        }

        return null;
    }

    public static string Truncate(string value, int maximumLength)
    {
        if (value.Length <= maximumLength)
        {
            return value;
        }

        return string.Concat(value.AsSpan(0, maximumLength), "…");
    }

    public static async Task<string> ReadErrorBodyAsync(
        HttpResponseMessage response,
        CancellationTokenSource timeout,
        CancellationToken originalToken,
        string label,
        int timeoutSeconds)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return Truncate(text.Trim(), MaximumErrorBodyLength);
        }
        catch (OperationCanceledException) when (!originalToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw Timeout(label, timeoutSeconds);
        }
        catch (HttpRequestException ex)
        {
            var statusCode = (int)response.StatusCode;
            throw new ProviderException(
                $"Could not read the error response from {label}: {ex.Message}",
                statusCode,
                ex,
                isTransient: ProviderException.IsRetryableStatus(statusCode));
        }
    }

    /// <summary>
    /// Reads the error body for a non-success response and opens the content stream, translating timeout and network
    /// failures into provider exceptions. The caller keeps ownership of <paramref name="response"/> and the returned stream.
    /// </summary>
    public static async Task<Stream> OpenResponseStreamAsync(
        HttpResponseMessage response,
        CancellationTokenSource timeout,
        CancellationToken originalToken,
        string label,
        int timeoutSeconds)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response, timeout, originalToken, label, timeoutSeconds).ConfigureAwait(false);
            throw HttpFailure(label, response, body);
        }

        try
        {
            return await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!originalToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw Timeout(label, timeoutSeconds);
        }
        catch (HttpRequestException ex)
        {
            throw Interrupted($"The {label} response stream could not be opened: {ex.Message}", ex);
        }
    }

    /// <summary>Parses a tool's JSON parameter schema, requiring a JSON object at the root.</summary>
    public static JsonElement ParseSchemaObject(ToolDefinition tool, string label)
    {
        try
        {
            using var document = JsonDocument.Parse(tool.ParametersSchemaJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document.RootElement.Clone();
            }
        }
        catch (JsonException ex)
        {
            throw new ProviderException(
                $"{label} cannot send tool '{tool.Name}' because its parameter schema is not valid JSON.",
                innerException: ex);
        }

        throw new ProviderException($"{label} cannot send tool '{tool.Name}' because its parameter schema is not a JSON object.");
    }

    /// <summary>
    /// Parses replayed tool-call arguments as a JSON object. Malformed or non-object arguments become an empty object
    /// so the replayed history stays wire-valid; the dispatcher rejects the call before execution.
    /// </summary>
    public static JsonElement ParseArgumentsObject(string? argumentsJson)
    {
        var json = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document.RootElement.Clone();
            }
        }
        catch (JsonException)
        {
            // Malformed model arguments cannot be represented as an object; send a valid empty object instead.
        }

        using var empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }

    /// <summary>Parses one streaming event payload, wrapping malformed JSON as a provider error.</summary>
    public static JsonDocument ParseEvent(string data, string label)
    {
        try
        {
            return JsonDocument.Parse(data);
        }
        catch (JsonException ex)
        {
            throw new ProviderException(
                $"{label} returned an invalid streaming event: {Truncate(data, 160)}",
                innerException: ex);
        }
    }

    public static string DescribeHttpFailure(string label, HttpResponseMessage response, string body)
    {
        var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase) ? string.Empty : $" {response.ReasonPhrase}";
        var detail = string.IsNullOrWhiteSpace(body) ? string.Empty : $": {body}";
        return $"{label} returned HTTP {(int)response.StatusCode}{reason}{detail}";
    }

    /// <summary>Returns an error message from either {"error":"text"} or {"error":{"message":"text"}}.</summary>
    public static string? TryGetErrorMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error))
        {
            return null;
        }

        if (error.ValueKind == JsonValueKind.String)
        {
            return error.GetString();
        }

        if (error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.String)
        {
            return message.GetString();
        }

        return error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : error.ToString();
    }

    public static int? TryGetInt(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(propertyName, out var element)
            || element.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        if (element.TryGetInt32(out var value))
        {
            return value;
        }

        if (element.TryGetInt64(out var longValue) && longValue is >= int.MinValue and <= int.MaxValue)
        {
            return (int)longValue;
        }

        return null;
    }

    public static decimal? TryGetDecimal(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(propertyName, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetDecimal(out var value) ? value : null,
            JsonValueKind.String => decimal.TryParse(element.GetString() ?? string.Empty, NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : null,
            _ => null,
        };
    }
}
