namespace MOSMOS.Models;

/// <summary>Protocol family spoken by a chat provider.</summary>
public enum ProviderKind
{
    Ollama,
    OpenAiCompatible,
    Anthropic,
    Gemini,
}
