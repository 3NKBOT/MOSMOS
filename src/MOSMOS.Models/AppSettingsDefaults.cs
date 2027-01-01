namespace MOSMOS.Models;

/// <summary>Fallback settings used when no configuration section is available and as the neutral starting point for tests.</summary>
public static class AppSettingsDefaults
{
    public const int DefaultAgentMaxIterations = 30;
    /// <summary>0 means unlimited iterations (no per-task model request cap).</summary>
    public const int UnlimitedAgentMaxIterations = 0;
    public const int MinimumAgentMaxIterations = 0;
    public const int MaximumAgentMaxIterations = 10000;
    /// <summary>0 means no cumulative token budget for an agent task.</summary>
    public const int DefaultAgentMaxTotalTokens = 0;
    public const int MinimumAgentMaxTotalTokens = 0;
    public const int MaximumAgentMaxTotalTokens = 10_000_000;
    public const int DefaultRequestRetries = 2;
    public const int MinimumRequestRetries = 0;
    public const int MaximumRequestRetries = 5;
    public const int DefaultContextReferenceBudgetCharacters = 6000;
    public const int MinimumContextReferenceBudgetCharacters = 1500;
    public const int MaximumContextReferenceBudgetCharacters = 20000;
    public const int DefaultContextWindowTokens = 32768;
    public const int DefaultCompactionTriggerPercent = 75;
    public const int DefaultCompactionTargetPercent = 65;
    public const int MinimumCompactionTriggerPercent = 40;
    public const int MaximumCompactionTriggerPercent = 95;
    public const int MinimumCompactionTargetPercent = 20;
    public const int MaximumCompactionTargetPercent = 90;

    /// <summary>
    /// Essential tool set offered in Lite mode for small local models. It includes web research and the approval-gated
    /// command tool so the agent can look up documentation and install missing tools without switching out of Lite mode.
    /// </summary>
    public static readonly IReadOnlyList<string> LiteModeToolNames =
    [
        "list_files", "read_file", "search_files",
        "search_web", "read_webpage",
        "create_file", "write_file", "edit_file",
        "build_project", "run_tests", "run_command",
        "update_task_plan", "ask_user",
    ];

    /// <summary>Built-in safe read-only command presets (executable + subcommand) that may be auto-approved in trusted workspaces.</summary>
    public static readonly IReadOnlyList<(string Executable, string Subcommand)> SafeCommandPresets =
    [
        ("git", "status"), ("git", "diff"), ("git", "log"),
        ("dotnet", "build"), ("dotnet", "test"),
    ];
    public const int MaximumMaxOutputTokens = 1_000_000;
    public static readonly IReadOnlyList<string> ReasoningEffortOptions = ["off", "low", "medium", "high"];
    public const string DuckDuckGoSearchProvider = "duckduckgo";
    public const string SearxngSearchProvider = "searxng";
    public const string DefaultWebSearchProvider = DuckDuckGoSearchProvider;
    public const string DefaultSearchEndpoint = "http://localhost:8080";
    public const string DefaultTheme = "forge";
    public static readonly IReadOnlyList<string> ThemeIds = ["forge", "midnight", "verdant", "amethyst", "daylight", "mono", "hacker", "tokyo", "catppuccin", "dracula", "gruvbox", "nord", "rosepine", "solarized", "amber", "cyan", "paper", "solarized-light", "gruvbox-light", "nord-light"];
    public const string DefaultInterfaceFont = "workbench";
    public static readonly IReadOnlyList<string> InterfaceFontIds = ["workbench", "classic", "mono", "serif"];
    public const string DefaultConversationWidth = "balanced";
    public static readonly IReadOnlyList<string> ConversationWidthIds = ["narrow", "balanced", "wide", "full"];
    public const string DefaultLanguage = "en";
    public static readonly IReadOnlyList<string> LanguageIds = ["en", "fr", "ar"];
    public const string DefaultTextSize = "default";
    public static readonly IReadOnlyList<string> TextSizeIds = ["small", "default", "large", "xlarge"];
    public const string DefaultCodePreviewTheme = "auto";
    public static readonly IReadOnlyList<string> CodePreviewThemeIds = ["auto", "one-dark", "monokai", "dracula", "github-light"];
    public const string ManualOpenAiCompatibleId = "openai-compatible";
    public const string AnthropicId = "anthropic";
    public const string GeminiId = "google-gemini";
    /// <summary>Key used in the DPAPI secret store for the optional MCP bearer token.</summary>
    public const string McpSecretKey = "mcp:server";
    public const string DefaultSystemPrompt =
        "You are MOSMOS, a focused coding assistant. Be accurate, concise, and explicit about uncertainty. " +
        "When you show code, use fenced code blocks with a language tag. Never claim to have read, changed, or executed " +
        "anything unless a tool result in this conversation shows that you did.";

    /// <summary>Default protected paths: version-control metadata and MOSMOS workspace data are never edited or deleted.</summary>
    public static List<string> CreateDefaultProtectedPaths() => [".git/**", ".mosmos/**"];

    public static string NormalizeWebSearchProvider(string? provider) =>
        string.IsNullOrWhiteSpace(provider) ? DefaultWebSearchProvider : provider.Trim().ToLowerInvariant();

    public static bool IsKnownWebSearchProvider(string? provider) =>
        NormalizeWebSearchProvider(provider) is DuckDuckGoSearchProvider or SearxngSearchProvider;

    public static bool IsSearxngWebSearchProvider(string? provider) =>
        string.Equals(NormalizeWebSearchProvider(provider), SearxngSearchProvider, StringComparison.Ordinal);

    public static string NormalizeReasoningEffort(string? effort) =>
        string.IsNullOrWhiteSpace(effort) ? string.Empty : effort.Trim().ToLowerInvariant();

    public static string NormalizeTheme(string? theme)
    {
        if (string.IsNullOrWhiteSpace(theme))
        {
            return DefaultTheme;
        }

        var normalized = theme.Trim().ToLowerInvariant();
        // "dark" was listed as a valid theme id in saved-settings validation before any matching theme existed;
        // map it to the closest real dark theme so old settings files keep loading instead of being reset.
        return normalized == "dark" ? "midnight" : normalized;
    }

    public static bool IsKnownTheme(string? theme) =>
        ThemeIds.Contains(NormalizeTheme(theme), StringComparer.Ordinal);

    public static string NormalizeInterfaceFont(string? font) =>
        string.IsNullOrWhiteSpace(font) ? DefaultInterfaceFont : font.Trim().ToLowerInvariant();

    public static bool IsKnownInterfaceFont(string? font) =>
        InterfaceFontIds.Contains(NormalizeInterfaceFont(font), StringComparer.Ordinal);

    public static string NormalizeConversationWidth(string? width) =>
        string.IsNullOrWhiteSpace(width) ? DefaultConversationWidth : width.Trim().ToLowerInvariant();

    public static bool IsKnownConversationWidth(string? width) =>
        ConversationWidthIds.Contains(NormalizeConversationWidth(width), StringComparer.Ordinal);

    public static string NormalizeLanguage(string? language)
    {
        var normalized = string.IsNullOrWhiteSpace(language) ? DefaultLanguage : language.Trim().ToLowerInvariant();
        return normalized switch
        {
            "english" => "en",
            "france" or "french" or "français" or "francais" => "fr",
            "arabic" or "العربية" => "ar",
            _ => normalized,
        };
    }

    public static bool IsKnownLanguage(string? language) =>
        LanguageIds.Contains(NormalizeLanguage(language), StringComparer.Ordinal);

    public static string NormalizeTextSize(string? textSize) =>
        string.IsNullOrWhiteSpace(textSize) ? DefaultTextSize : textSize.Trim().ToLowerInvariant();

    public static bool IsKnownTextSize(string? textSize) =>
        TextSizeIds.Contains(NormalizeTextSize(textSize), StringComparer.Ordinal);

    public static string NormalizeCodePreviewTheme(string? codeTheme) =>
        string.IsNullOrWhiteSpace(codeTheme) ? DefaultCodePreviewTheme : codeTheme.Trim().ToLowerInvariant();

    public static bool IsKnownCodePreviewTheme(string? codeTheme) =>
        CodePreviewThemeIds.Contains(NormalizeCodePreviewTheme(codeTheme), StringComparer.Ordinal);

    public static bool IsKnownReasoningEffort(string? effort)
    {
        var normalized = NormalizeReasoningEffort(effort);
        return normalized.Length == 0 || ReasoningEffortOptions.Contains(normalized, StringComparer.Ordinal);
    }

    public static AppSettings Create()
    {
        var providers = new List<ProviderConfiguration>
        {
            LocalProviderPresets.CreateConfiguration(LocalProviderPresets.All[0]),
        };

        providers.Add(new ProviderConfiguration
        {
            Id = ManualOpenAiCompatibleId,
            DisplayName = "OpenAI-compatible",
            Kind = ProviderKind.OpenAiCompatible,
            BaseUrl = "https://api.openai.com/v1",
            ApiKey = string.Empty,
            IsEnabled = false,
            TimeoutSeconds = 120,
        });

        providers.Add(new ProviderConfiguration
        {
            Id = AnthropicId,
            DisplayName = "Anthropic",
            Kind = ProviderKind.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            ApiKey = string.Empty,
            IsEnabled = false,
            TimeoutSeconds = 120,
        });

        providers.Add(new ProviderConfiguration
        {
            Id = GeminiId,
            DisplayName = "Google Gemini",
            Kind = ProviderKind.Gemini,
            BaseUrl = "https://generativelanguage.googleapis.com/v1beta",
            ApiKey = string.Empty,
            IsEnabled = false,
            TimeoutSeconds = 120,
        });

        return new AppSettings
        {
            Providers = providers,
            SelectedProviderId = LocalProviderPresets.OllamaId,
            SelectedModelId = null,
            SystemPrompt = DefaultSystemPrompt,
            Temperature = 0.2,
            AutoDetectLocalProviders = true,
            InternetAccessEnabled = true,
            WebSearchProvider = DefaultWebSearchProvider,
            SearchEndpoint = DefaultSearchEndpoint,
        };
    }
}
