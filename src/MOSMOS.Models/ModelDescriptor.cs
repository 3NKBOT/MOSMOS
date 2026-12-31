namespace MOSMOS.Models;

/// <summary>A model offered by a configured provider.</summary>
public sealed record ModelDescriptor(string ProviderId, string ProviderName, string ModelId, string DisplayName)
{
    /// <summary>Model context capacity reported by the provider, when available.</summary>
    public int? ContextWindowTokens { get; init; }

    /// <summary>Whether the provider reports native tool-calling support, when known.</summary>
    public bool? SupportsTools { get; init; }

    /// <summary>Whether the provider reports image input support, when known.</summary>
    public bool? SupportsVision { get; init; }

    /// <summary>Whether the model is free to use (OpenRouter pricing reports zero for prompt and completion), when known.</summary>
    public bool? IsFree { get; init; }

    public string QualifiedId => $"{ProviderId}/{ModelId}";
}
