namespace MOSMOS.Models;

/// <summary>One built-in preset for a well-known hosted AI provider that uses an API key.</summary>
public sealed record CloudProviderPreset(
    string Id,
    string DisplayName,
    ProviderKind Kind,
    string DefaultBaseUrl,
    string Description);

/// <summary>Default endpoints and protocol kinds for well-known cloud AI providers.</summary>
public static class CloudProviderPresets
{
    public const string OpenAiId = "openai";
    public const string AnthropicId = AppSettingsDefaults.AnthropicId;
    public const string GeminiId = AppSettingsDefaults.GeminiId;
    public const string XaiId = "xai";
    public const string OpenRouterId = "openrouter";
    public const string GroqId = "groq";
    public const string DeepSeekId = "deepseek";
    public const string MistralId = "mistral";
    public const string TogetherId = "together";
    public const string FireworksId = "fireworks";
    public const string CerebrasId = "cerebras";

    public static IReadOnlyList<CloudProviderPreset> All { get; } =
    [
        new(
            OpenAiId,
            "OpenAI",
            ProviderKind.OpenAiCompatible,
            "https://api.openai.com/v1",
            "GPT models. Create an API key at platform.openai.com/api-keys and paste it into the key field."),
        new(
            AnthropicId,
            "Anthropic",
            ProviderKind.Anthropic,
            "https://api.anthropic.com",
            "Claude models via the Anthropic Messages API. Create a key at console.anthropic.com and use the base URL without /v1."),
        new(
            GeminiId,
            "Google Gemini",
            ProviderKind.Gemini,
            "https://generativelanguage.googleapis.com/v1beta",
            "Gemini models. Create a key at aistudio.google.com/apikey; the base URL includes the API version prefix."),
        new(
            XaiId,
            "xAI (Grok)",
            ProviderKind.OpenAiCompatible,
            "https://api.x.ai/v1",
            "Grok models. Create an API key at console.x.ai."),
        new(
            OpenRouterId,
            "OpenRouter",
            ProviderKind.OpenAiCompatible,
            "https://openrouter.ai/api/v1",
            "One API key for models from many providers. Create a key at openrouter.ai/keys."),
        new(
            GroqId,
            "Groq",
            ProviderKind.OpenAiCompatible,
            "https://api.groq.com/openai/v1",
            "Fast open-weight models. Create an API key at console.groq.com/keys."),
        new(
            DeepSeekId,
            "DeepSeek",
            ProviderKind.OpenAiCompatible,
            "https://api.deepseek.com/v1",
            "DeepSeek chat and reasoning models. Create an API key at platform.deepseek.com/api_keys."),
        new(
            MistralId,
            "Mistral AI",
            ProviderKind.OpenAiCompatible,
            "https://api.mistral.ai/v1",
            "Mistral models. Create an API key at console.mistral.ai/api-keys."),
        new(
            TogetherId,
            "Together AI",
            ProviderKind.OpenAiCompatible,
            "https://api.together.xyz/v1",
            "Hosted open models. Create an API key at api.together.ai/settings/api-keys."),
        new(
            FireworksId,
            "Fireworks AI",
            ProviderKind.OpenAiCompatible,
            "https://api.fireworks.ai/inference/v1",
            "Hosted open models. Create an API key at fireworks.ai/account/api-keys."),
        new(
            CerebrasId,
            "Cerebras",
            ProviderKind.OpenAiCompatible,
            "https://api.cerebras.ai/v1",
            "Fast open-model inference. Create an API key at cloud.cerebras.ai."),
    ];

    public static CloudProviderPreset? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(preset => string.Equals(preset.Id, id, StringComparison.OrdinalIgnoreCase));

    public static ProviderConfiguration CreateConfiguration(CloudProviderPreset preset, bool isEnabled = false)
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
            IsAutoDetected = false,
            TimeoutSeconds = 120,
        };
    }
}
