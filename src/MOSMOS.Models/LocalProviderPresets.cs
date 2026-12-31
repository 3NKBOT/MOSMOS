namespace MOSMOS.Models;

/// <summary>One built-in local AI engine preset that MOSMOS can detect automatically.</summary>
public sealed record LocalProviderPreset(
    string Id,
    string DisplayName,
    ProviderKind Kind,
    string DefaultBaseUrl,
    string Description);

/// <summary>Default endpoints and provider configurations for the supported local AI engines.</summary>
public static class LocalProviderPresets
{
    public const string OllamaId = "ollama-local";
    public const string LmStudioId = "lmstudio-local";
    public const string StrataId = "strata-local";

    public static IReadOnlyList<LocalProviderPreset> All { get; } =
    [
        new(
            OllamaId,
            "Ollama (local)",
            ProviderKind.Ollama,
            "http://localhost:11434",
            "Native Ollama API. Default local port 11434."),
        new(
            LmStudioId,
            "LM Studio (local)",
            ProviderKind.OpenAiCompatible,
            "http://localhost:1234/v1",
            "OpenAI-compatible LM Studio local server. Default port 1234."),
        new(
            StrataId,
            "Strata (local)",
            ProviderKind.OpenAiCompatible,
            "http://localhost:8080/v1",
            "OpenAI-compatible Strata local server. Default port 8080."),
    ];

    public static LocalProviderPreset? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(preset => string.Equals(preset.Id, id, StringComparison.OrdinalIgnoreCase));

    public static ProviderConfiguration CreateConfiguration(LocalProviderPreset preset, bool isEnabled = true)
    {
        ArgumentNullException.ThrowIfNull(preset);

        return new ProviderConfiguration
        {
            Id = preset.Id,
            DisplayName = preset.DisplayName,
            Kind = preset.Kind,
            BaseUrl = preset.DefaultBaseUrl,
            ApiKey = string.Empty,
            IsEnabled = isEnabled,
            IsAutoDetected = true,
            TimeoutSeconds = 120,
        };
    }
}
