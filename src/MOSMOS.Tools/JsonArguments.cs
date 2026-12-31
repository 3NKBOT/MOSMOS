using System.Text.Json;

namespace MOSMOS.Tools;

/// <summary>Typed, strict reads from a tool's JSON argument object.</summary>
internal readonly struct JsonArguments
{
    private readonly JsonElement _root;

    public JsonArguments(JsonElement root)
    {
        _root = root;
    }

    public bool RejectUnknownProperties(IReadOnlySet<string> allowed, out string? error)
    {
        foreach (var property in _root.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                error = $"Unknown argument '{property.Name}'. Allowed arguments: {string.Join(", ", allowed.OrderBy(name => name, StringComparer.Ordinal))}.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public bool TryGetString(string name, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!_root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            error = $"Argument '{name}' must be a string.";
            return false;
        }

        value = element.GetString();
        return true;
    }

    public bool TryGetBool(string name, bool defaultValue, out bool value, out string? error)
    {
        value = defaultValue;
        error = null;
        if (!_root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"Argument '{name}' must be a boolean.";
            return false;
        }

        value = element.GetBoolean();
        return true;
    }

    public bool TryGetInt(string name, int defaultValue, out int value, out string? error)
    {
        value = defaultValue;
        error = null;
        if (!_root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var parsed))
        {
            error = $"Argument '{name}' must be an integer.";
            return false;
        }

        value = parsed;
        return true;
    }
}
