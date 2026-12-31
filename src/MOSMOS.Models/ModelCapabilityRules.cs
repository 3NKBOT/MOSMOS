namespace MOSMOS.Models;

/// <summary>Classifies whether a model id belongs to a chat/tool-calling model rather than audio, image, or special-purpose endpoints.</summary>
public static class ModelCapabilityRules
{
    private static readonly string[] NonChatTokens =
    [
        "tts", "whisper", "orpheus", "lyria", "transcribe", "transcription", "asr",
        "embedding", "embed", "aqa", "imagen", "image", "veo", "guard", "safeguard",
        "rerank", "moderation", "speech",
    ];

    private static readonly string[] NonChatSubstrings =
    [
        "nano-banana", "computer-use", "deep-research", "antigravity", "prompt-guard",
        "robotics-er", "text-to-speech", "speech-to-text",
    ];

    public static bool IsKnownNonChatModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return true;
        }

        var normalized = modelId.Trim().ToLowerInvariant();
        if (NonChatSubstrings.Any(normalized.Contains))
        {
            return true;
        }

        var tokens = normalized.Split(['-', '_', '/', '.', ':'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(token => NonChatTokens.Contains(token, StringComparer.Ordinal));
    }

    public static bool IsToolCapableChatModel(string? modelId, bool? declaredSupportsTools = null) =>
        !string.IsNullOrWhiteSpace(modelId)
        && declaredSupportsTools != false
        && !IsKnownNonChatModel(modelId);

    /// <summary>Model-level rejections that will keep failing on every retry and should not be attempted again in the session.</summary>
    public static bool IsPermanentModelFailure(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return (message.Contains("tool calling", StringComparison.OrdinalIgnoreCase)
                && message.Contains("not supported", StringComparison.OrdinalIgnoreCase))
            || message.Contains("does not support chat completions", StringComparison.OrdinalIgnoreCase)
            || message.Contains("requires terms acceptance", StringComparison.OrdinalIgnoreCase)
            || message.Contains("multiturn chat is not enabled", StringComparison.OrdinalIgnoreCase)
            || message.Contains("no longer available to new users", StringComparison.OrdinalIgnoreCase);
    }
}
