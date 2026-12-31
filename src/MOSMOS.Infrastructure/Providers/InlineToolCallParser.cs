using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MOSMOS.Models;

namespace MOSMOS.Infrastructure.Providers;

/// <summary>
/// Recovers tool calls that an OpenAI-compatible server leaves inside the assistant text because its chat template
/// emitted tool-call markup the server did not parse. Supported blocks: Qwen3-Coder XML
/// (<c>&lt;tool_call&gt;&lt;function=name&gt;&lt;parameter=key&gt;value&lt;/parameter&gt;&lt;/function&gt;&lt;/tool_call&gt;</c>),
/// JSON objects inside <c>&lt;tool_call&gt;</c>, and Kimi-style <c>&lt;|tool_call_begin|&gt;</c> blocks.
/// Ordinary text, including marker prefixes split across stream chunks, passes through unchanged.
/// </summary>
internal sealed partial class InlineToolCallParser
{
    private const string XmlStart = "<tool_call>";
    private const string XmlEnd = "</tool_call>";
    private const string KimiStart = "<|tool_call_begin|>";
    private const string KimiEnd = "<|tool_call_end|>";
    private const string KimiArgumentSeparator = "<|tool_call_argument_begin|>";

    private readonly StringBuilder _pending = new();
    private readonly StringBuilder _text = new();
    private readonly List<ToolCall> _calls = [];
    private string? _openStart;
    private string? _openEnd;
    private static int _globalNextCallId;

    /// <summary>Feeds the next assistant content chunk.</summary>
    public void Append(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        _pending.Append(chunk);
        Scan(isFinal: false);
    }

    /// <summary>Signals the end of the response and flushes any held text.</summary>
    public void Complete() => Scan(isFinal: true);

    /// <summary>Returns plain text that is ready to stream to the client.</summary>
    public string TakeText()
    {
        if (_text.Length == 0)
        {
            return string.Empty;
        }

        var value = _text.ToString();
        _text.Clear();
        return value;
    }

    /// <summary>Returns tool calls recovered from completed markup blocks.</summary>
    public IReadOnlyList<ToolCall> TakeCalls()
    {
        if (_calls.Count == 0)
        {
            return [];
        }

        var value = _calls.ToArray();
        _calls.Clear();
        return value;
    }

    private void Scan(bool isFinal)
    {
        while (true)
        {
            var pending = _pending.ToString();

            if (_openEnd is not null)
            {
                var end = pending.IndexOf(_openEnd, StringComparison.Ordinal);
                if (end < 0)
                {
                    if (!isFinal)
                    {
                        return;
                    }

                    // Unterminated block: keep it as ordinary text rather than dropping model output.
                    _text.Append(_openStart).Append(pending);
                    _pending.Clear();
                    _openStart = null;
                    _openEnd = null;
                    return;
                }

                var inner = pending[..end];
                _pending.Remove(0, end + _openEnd.Length);
                var startMarker = _openStart!;
                var endMarker = _openEnd;
                _openStart = null;
                _openEnd = null;

                var parsed = ParseBlock(inner, startMarker);
                if (parsed.Count > 0)
                {
                    _calls.AddRange(parsed);
                }
                else
                {
                    _text.Append(startMarker).Append(inner).Append(endMarker);
                }

                continue;
            }

            var (startIndex, startFound, endFound) = FindStart(pending);
            if (startIndex >= 0)
            {
                if (startIndex > 0)
                {
                    var before = pending[..startIndex];
                    if (!string.IsNullOrWhiteSpace(before))
                    {
                        _text.Append(before);
                    }
                }

                _openStart = startFound;
                _openEnd = endFound;
                _pending.Remove(0, startIndex + startFound.Length);
                continue;
            }

            if (isFinal)
            {
                _text.Append(pending);
                _pending.Clear();
                return;
            }

            var hold = PartialStartSuffixLength(pending);
            // Hold trailing line breaks too: they are usually formatting around a tool-call block, and if they are
            // ordinary text they are flushed with the next chunk (or at completion) without changing the output.
            var contentEnd = pending.Length - hold;
            while (contentEnd > 0 && pending[contentEnd - 1] is '\r' or '\n')
            {
                contentEnd--;
            }

            if (contentEnd > 0)
            {
                _text.Append(pending, 0, contentEnd);
                _pending.Remove(0, contentEnd);
            }

            return;
        }
    }

    private static (int Index, string Start, string End) FindStart(string pending)
    {
        var index = -1;
        var start = string.Empty;
        var end = string.Empty;

        var xml = pending.IndexOf(XmlStart, StringComparison.Ordinal);
        if (xml >= 0)
        {
            index = xml;
            start = XmlStart;
            end = XmlEnd;
        }

        var kimi = pending.IndexOf(KimiStart, StringComparison.Ordinal);
        if (kimi >= 0 && (index < 0 || kimi < index))
        {
            index = kimi;
            start = KimiStart;
            end = KimiEnd;
        }

        return (index, start, end);
    }

    private static int PartialStartSuffixLength(string pending)
    {
        var best = 0;
        foreach (var marker in new[] { XmlStart, KimiStart })
        {
            var max = Math.Min(marker.Length - 1, pending.Length);
            for (var length = max; length > best; length--)
            {
                if (pending.EndsWith(marker.AsSpan(0, length), StringComparison.Ordinal))
                {
                    best = length;
                    break;
                }
            }
        }

        return best;
    }

    private List<ToolCall> ParseBlock(string inner, string startMarker)
    {
        var calls = new List<ToolCall>();
        var trimmed = inner.Trim();
        if (trimmed.Length == 0)
        {
            return calls;
        }

        if (trimmed[0] == '{')
        {
            var jsonCall = TryParseJsonCall(trimmed);
            if (jsonCall is not null)
            {
                calls.Add(jsonCall);
                return calls;
            }
        }

        if (string.Equals(startMarker, KimiStart, StringComparison.Ordinal))
        {
            var kimiCall = TryParseKimiCall(trimmed);
            if (kimiCall is not null)
            {
                calls.Add(kimiCall);
                return calls;
            }
        }

        var functions = FunctionPattern().Matches(trimmed);
        for (var i = 0; i < functions.Count; i++)
        {
            var match = functions[i];
            var name = match.Groups["name"].Value.Trim();
            if (name.Length == 0)
            {
                continue;
            }

            var contentStart = match.Index + match.Length;
            var nextStart = i + 1 < functions.Count ? functions[i + 1].Index : trimmed.Length;
            var closeIndex = trimmed.IndexOf("</function>", contentStart, StringComparison.Ordinal);
            var contentEnd = closeIndex >= 0 && closeIndex < nextStart ? closeIndex : nextStart;
            var body = trimmed[contentStart..contentEnd];

            var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match parameter in ParameterPattern().Matches(body))
            {
                arguments[parameter.Groups["name"].Value.Trim()] =
                    NormalizeParameterValue(parameter.Groups["value"].Value);
            }

            calls.Add(NextCall(name, JsonSerializer.Serialize(arguments)));
        }

        return calls;
    }

    private ToolCall? TryParseJsonCall(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var function = root.TryGetProperty("function", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;
            if (!function.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var name = nameElement.GetString()?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            var arguments = "{}";
            if (function.TryGetProperty("arguments", out var argumentsElement)
                || function.TryGetProperty("parameters", out argumentsElement))
            {
                arguments = argumentsElement.ValueKind switch
                {
                    JsonValueKind.String => string.IsNullOrWhiteSpace(argumentsElement.GetString())
                        ? "{}"
                        : argumentsElement.GetString()!,
                    JsonValueKind.Null => "{}",
                    _ => argumentsElement.GetRawText(),
                };
            }

            return NextCall(name, arguments);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private ToolCall? TryParseKimiCall(string trimmed)
    {
        var separator = trimmed.IndexOf(KimiArgumentSeparator, StringComparison.Ordinal);
        var header = separator >= 0 ? trimmed[..separator] : trimmed;
        var arguments = separator >= 0
            ? trimmed[(separator + KimiArgumentSeparator.Length)..].Trim()
            : "{}";

        var name = header.Trim();
        var colon = name.LastIndexOf(':');
        if (colon > 0)
        {
            name = name[..colon];
        }

        var dot = name.LastIndexOf('.');
        if (dot >= 0)
        {
            name = name[(dot + 1)..];
        }

        if (name.Length == 0 || !KimiNamePattern().IsMatch(name))
        {
            return null;
        }

        return NextCall(name, arguments.Length == 0 ? "{}" : arguments);
    }

    private static string NormalizeParameterValue(string value)
    {
        if (value.StartsWith("\r\n", StringComparison.Ordinal))
        {
            value = value[2..];
        }
        else if (value.StartsWith("\n", StringComparison.Ordinal))
        {
            value = value[1..];
        }

        if (value.EndsWith("\r\n", StringComparison.Ordinal))
        {
            value = value[..^2];
        }
        else if (value.EndsWith("\n", StringComparison.Ordinal))
        {
            value = value[..^1];
        }

        return value;
    }

    private ToolCall NextCall(string name, string arguments) =>
        new($"inline_call_{Interlocked.Increment(ref _globalNextCallId) - 1}", name, arguments);

    [GeneratedRegex(@"<function\s*=\s*(?<name>[A-Za-z0-9_.\-]+)\s*>", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionPattern();

    [GeneratedRegex(
        @"<parameter\s*=\s*(?<name>[A-Za-z0-9_.\-]+)\s*>(?<value>.*?)</parameter>",
        RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ParameterPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex KimiNamePattern();
}
