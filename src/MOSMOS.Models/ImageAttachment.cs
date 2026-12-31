namespace MOSMOS.Models;

/// <summary>Image input attached to a user message. Bytes are carried as base64 without a data-URI prefix.</summary>
public sealed record ImageAttachment(string MediaType, string Base64Data, string? Name = null);

/// <summary>Shared limits and validation for image inputs across providers.</summary>
public static class ImageAttachmentRules
{
    public const int MaximumImagesPerMessage = 4;
    public const int MaximumBytesPerImage = 5 * 1024 * 1024;
    public const int MaximumImagesPerRequest = 8;

    public static readonly IReadOnlySet<string> SupportedMediaTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/webp",
        "image/gif",
    };

    public static bool TryValidate(ImageAttachment? attachment, out string error)
    {
        if (attachment is null)
        {
            error = "An image attachment is empty.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(attachment.MediaType)
            || !SupportedMediaTypes.Contains(attachment.MediaType.Trim()))
        {
            error = $"Unsupported image type '{attachment.MediaType}'. Supported types are PNG, JPEG, WebP and GIF.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(attachment.Base64Data))
        {
            error = "An image attachment has no data.";
            return false;
        }

        var base64 = attachment.Base64Data.Trim();
        if (base64.Length > (MaximumBytesPerImage * 4 / 3) + 16)
        {
            error = $"An image attachment exceeds the {MaximumBytesPerImage / (1024 * 1024)} MB limit.";
            return false;
        }

        var padding = base64.EndsWith("==", StringComparison.Ordinal) ? 2 : base64.EndsWith('=') ? 1 : 0;
        var byteCount = (base64.Length / 4) * 3 - padding;
        if (byteCount <= 0 || byteCount > MaximumBytesPerImage)
        {
            error = $"An image attachment must be between 1 byte and {MaximumBytesPerImage / (1024 * 1024)} MB.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool IsSupportedExtension(string? extension) => extension?.ToLowerInvariant() switch
    {
        ".png" => true,
        ".jpg" or ".jpeg" => true,
        ".webp" => true,
        ".gif" => true,
        _ => false,
    };

    public static string? MediaTypeForExtension(string? extension) => extension?.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => null,
    };

    public static bool HasImages(IEnumerable<ChatMessage> messages) =>
        messages.Any(message => message.Images is { Count: > 0 });

    public static string? ValidateMessages(IEnumerable<ChatMessage> messages)
    {
        var total = 0;
        foreach (var message in messages)
        {
            if (message.Images is null || message.Images.Count == 0)
            {
                continue;
            }

            if (message.Role != ChatRole.User)
            {
                return "Images can only be attached to user messages.";
            }

            if (message.Images.Count > MaximumImagesPerMessage)
            {
                return $"A message can include at most {MaximumImagesPerMessage} images.";
            }

            foreach (var image in message.Images)
            {
                if (!TryValidate(image, out var error))
                {
                    return error;
                }
            }

            total += message.Images.Count;
            if (total > MaximumImagesPerRequest)
            {
                return $"A request can include at most {MaximumImagesPerRequest} images.";
            }
        }

        return null;
    }
}

/// <summary>Name-based fallback used only when the provider catalog does not advertise vision support.</summary>
public static class ModelVisionHeuristics
{
    private static readonly string[] VisionFragments =
    [
        "gpt-4o", "gpt-4.1", "gpt-4-turbo", "gpt-4-vision", "gpt-5", "chatgpt-4o",
        "o1", "o3", "o4-mini", "claude", "gemini", "llava", "bakllava", "moondream",
        "minicpm-v", "qwen2-vl", "qwen2.5-vl", "qwen3-vl", "qwen3.5", "qvq", "gemma3", "gemma-3",
        "pixtral", "llama3.2-vision", "llama-3.2-vision", "llama4", "llama-4",
        "phi-3.5-vision", "phi-3-vision", "phi-4-multimodal", "phi-4-reasoning-plus",
        "internvl", "cogvlm", "glm-4v", "glm-4.1v", "glm-4.5v", "kimi-vl", "mistral-small-3.1",
        "vision", "-vl", "_vl", "multimodal", "grok-2-vision", "grok-3", "grok-4",
    ];

    public static bool IsLikelyVisionModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var normalized = modelId.Trim().ToLowerInvariant();
        if (normalized.Contains("embedding", StringComparison.Ordinal)
            || normalized.Contains("whisper", StringComparison.Ordinal)
            || normalized.Contains("tts", StringComparison.Ordinal)
            || normalized.Contains("dall-e", StringComparison.Ordinal))
        {
            return false;
        }

        return VisionFragments.Any(fragment => normalized.Contains(fragment, StringComparison.Ordinal));
    }
}
