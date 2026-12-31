namespace MOSMOS.Models;

/// <summary>User-editable connection settings for one model provider.</summary>
public sealed record ProviderConfiguration
{
    public string Id { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public ProviderKind Kind { get; init; }

    /// <summary>Absolute HTTP(S) base URL. For OpenAI-compatible servers this normally includes the version prefix, for example https://api.openai.com/v1.</summary>
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>Optional bearer token, supplied in memory by the settings service. It is persisted encrypted with Windows DPAPI, never as plaintext in settings.json.</summary>
    public string ApiKey { get; init; } = string.Empty;

    public bool IsEnabled { get; init; } = true;

    /// <summary>
    /// True for the built-in local engine presets (Ollama, LM Studio, Strata) that MOSMOS probes and enables or
    /// disables automatically. Turning a preset off in Settings clears this flag so the manual choice is respected.
    /// </summary>
    public bool IsAutoDetected { get; init; }

    /// <summary>Request timeout in seconds. For streamed chat responses, the deadline restarts when an event arrives.</summary>
    public int TimeoutSeconds { get; init; } = 120;

    /// <summary>
    /// Context capacity in tokens used by MOSMOS compaction and, for Ollama, sent as options.num_ctx so the loaded
    /// window matches the agent. Blank uses the local default (32768).
    /// </summary>
    public int? ContextWindowTokens { get; init; }

    /// <summary>Optional response token cap (Ollama num_predict / OpenAI-compatible max_tokens). Blank leaves the provider default.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>Optional reasoning control: blank (model default), off, low, medium or high.</summary>
    public string ReasoningEffort { get; init; } = string.Empty;

    /// <summary>Optional Ollama model keep-alive duration such as 30m or -1. Blank leaves the server default.</summary>
    public string KeepAlive { get; init; } = string.Empty;

    /// <summary>Optional arbitrary key-value provider options passed through to the adapter.</summary>
    public IReadOnlyDictionary<string, string>? ExtraOptions { get; init; }
}
