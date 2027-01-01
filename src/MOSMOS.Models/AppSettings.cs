namespace MOSMOS.Models;

/// <summary>All persisted MOSMOS settings. Treat instances returned by the settings service as immutable snapshots.</summary>
public sealed record AppSettings
{
    /// <summary>
    /// Mutable list for Microsoft.Extensions.Configuration binding. Application code replaces the whole settings snapshot
    /// rather than mutating this list in place.
    /// </summary>
    public List<ProviderConfiguration> Providers { get; init; } = [];

    /// <summary>
    /// Preset provider ids the user removed in Settings. Auto-detection and the Settings draft do not re-add these
    /// local presets; adding the preset again removes its id from this list.
    /// </summary>
    public List<string> HiddenPresetIds { get; init; } = [];

    public string? SelectedProviderId { get; init; }

    public string? SelectedModelId { get; init; }

    public string SystemPrompt { get; init; } = string.Empty;

    public double Temperature { get; init; } = 0.2;

    /// <summary>UI colour theme id: <c>forge</c> (default), <c>midnight</c>, <c>verdant</c>, <c>amethyst</c>, <c>daylight</c>, <c>mono</c>, <c>hacker</c>, <c>tokyo</c>, <c>catppuccin</c>, <c>dracula</c>, <c>gruvbox</c>, <c>nord</c>, <c>rosepine</c>, <c>solarized</c>, <c>amber</c>, <c>cyan</c>, <c>paper</c>, <c>solarized-light</c>, <c>gruvbox-light</c> or <c>nord-light</c>.</summary>
    public string Theme { get; init; } = AppSettingsDefaults.DefaultTheme;

    /// <summary>UI font preset: <c>workbench</c> (default), <c>classic</c>, <c>mono</c> or <c>serif</c>.</summary>
    public string InterfaceFont { get; init; } = AppSettingsDefaults.DefaultInterfaceFont;

    /// <summary>Conversation reading width: <c>narrow</c>, <c>balanced</c> (default), <c>wide</c> or <c>full</c>.</summary>
    public string ConversationWidth { get; init; } = AppSettingsDefaults.DefaultConversationWidth;

    /// <summary>Reduce padding and vertical gaps between conversation turns.</summary>
    public bool CompactConversation { get; init; }

    /// <summary>Show the subtle drafting grid behind an empty conversation.</summary>
    public bool ShowDraftingGrid { get; init; } = true;

    /// <summary>Show a subtle minimal doodle wallpaper behind chat messages.</summary>
    public bool ChatBackgroundPattern { get; init; } = true;

    /// <summary>Pause rotating loader/tool indicators and animated hover feedback.</summary>
    public bool ReducedMotion { get; init; }

    /// <summary>App interface language: <c>en</c> (default), <c>fr</c> or <c>ar</c>.</summary>
    public string Language { get; init; } = AppSettingsDefaults.DefaultLanguage;

    /// <summary>UI text size preset: <c>small</c>, <c>default</c>, <c>large</c> or <c>xlarge</c>.</summary>
    public string TextSize { get; init; } = AppSettingsDefaults.DefaultTextSize;

    /// <summary>Code preview colour theme id: <c>auto</c> (match app theme), <c>one-dark</c>, <c>monokai</c>, <c>dracula</c> or <c>github-light</c>.</summary>
    public string CodePreviewTheme { get; init; } = AppSettingsDefaults.DefaultCodePreviewTheme;

    public int AgentMaxIterations { get; init; } = AppSettingsDefaults.DefaultAgentMaxIterations;

    /// <summary>Cumulative prompt + completion token budget per agent task; 0 means no token budget.</summary>
    public int AgentMaxTotalTokens { get; init; } = AppSettingsDefaults.DefaultAgentMaxTotalTokens;

    /// <summary>Maximum retries after a transient provider failure before the request fails or falls back.</summary>
    public int RequestRetries { get; init; } = AppSettingsDefaults.DefaultRequestRetries;

    /// <summary>Maximum characters of project notes, repository map and code references injected into an agent task.</summary>
    public int ContextReferenceBudgetCharacters { get; init; } = AppSettingsDefaults.DefaultContextReferenceBudgetCharacters;

    /// <summary>Optional fallback provider used when the selected provider fails before streaming output.</summary>
    public string? FallbackProviderId { get; init; }

    /// <summary>Model id used with <see cref="FallbackProviderId"/>.</summary>
    public string? FallbackModelId { get; init; }

    /// <summary>Probe local Ollama, LM Studio and Strata endpoints automatically and enable reachable engines.</summary>
    public bool AutoDetectLocalProviders { get; init; } = true;

    public bool SubagentsEnabled { get; init; } = true;
    public int SubagentConcurrency { get; init; } = 1;

    public bool InternetAccessEnabled { get; init; } = true;

    /// <summary>Search backend for <c>search_web</c>: <c>duckduckgo</c> (keyless default) or <c>searxng</c>.</summary>
    public string WebSearchProvider { get; init; } = AppSettingsDefaults.DefaultWebSearchProvider;

    /// <summary>Base URL of a SearXNG instance; only used when <see cref="WebSearchProvider"/> is <c>searxng</c>.</summary>
    public string SearchEndpoint { get; init; } = AppSettingsDefaults.DefaultSearchEndpoint;

    /// <summary>Route each task to a model that matches its kind (coding, quick lookup, review) when a suitable model is available.</summary>
    public bool AutoRouteModels { get; init; }

    /// <summary>Expose tools from a configured MCP server to the agent. Disabled by default.</summary>
    public bool McpEnabled { get; init; }

    /// <summary>Absolute HTTP(S) URL of the MCP server endpoint.</summary>
    public string? McpServerUrl { get; init; }

    /// <summary>Optional HTTP/HTTPS proxy URL for outbound provider and web requests.</summary>
    public string? ProxyUrl { get; init; }

    /// <summary>Optional bearer token for the MCP server, supplied in memory by the settings service and persisted with DPAPI.</summary>
    public string McpAccessToken { get; init; } = string.Empty;

    /// <summary>Absolute path of the authorized workspace folder for agent tasks. Null when no workspace is selected.</summary>
    public string? WorkspacePath { get; init; }

    /// <summary>Whether the composer's access-permission selector is in Full access mode instead of Ask first.</summary>
    public bool FullAccess { get; init; }

    /// <summary>Whether the composer's agent mode selector is in Plan mode instead of Build mode.</summary>
    public bool PlanMode { get; init; }

    /// <summary>Workspace-relative tool rules evaluated before a tool runs. Deny wins over allow.</summary>
    public List<ToolPermissionRule> ToolPermissionRules { get; init; } = [];

    /// <summary>When non-empty, only commands matching one of these glob patterns may run.</summary>
    public List<string> AllowedCommands { get; init; } = [];

    /// <summary>Commands matching one of these glob patterns are always denied.</summary>
    public List<string> DeniedCommands { get; init; } = [];

    /// <summary>Workspace-relative path globs that file tools may never edit, create, or delete.</summary>
    public List<string> ProtectedPaths { get; init; } = AppSettingsDefaults.CreateDefaultProtectedPaths();

    /// <summary>Absolute workspace folders the user has explicitly trusted for edits, deletion, and commands.</summary>
    public List<string> TrustedWorkspacePaths { get; init; } = [];

    /// <summary>Offer only the essential tool set, run tool calls sequentially, and shorten tool guidance for small local models.</summary>
    public bool LiteMode { get; init; }

    /// <summary>Tool name globs that are never offered to the agent, for example "capture_screen" or "mcp_*".</summary>
    public List<string> DisabledTools { get; init; } = [];

    /// <summary>Estimated context usage percentage that triggers automatic compaction (40-95, default 75).</summary>
    public int CompactionTriggerPercent { get; init; } = AppSettingsDefaults.DefaultCompactionTriggerPercent;

    /// <summary>Estimated context usage percentage that compaction aims for (20-90, default 65).</summary>
    public int CompactionTargetPercent { get; init; } = AppSettingsDefaults.DefaultCompactionTargetPercent;

    /// <summary>Shorten old tool results to stubs before summarizing; keeps the newest exchanges intact.</summary>
    public bool CompactionMicrocompactEnabled { get; init; } = true;

    /// <summary>Ask the model (or utility model) to write the handoff summary during compaction; falls back to an extractive summary.</summary>
    public bool CompactionModelSummaries { get; init; } = true;

    /// <summary>Optional provider for compaction summaries and other utility work; requires <see cref="UtilityModelId"/>.</summary>
    public string? UtilityProviderId { get; init; }

    /// <summary>Model id used with <see cref="UtilityProviderId"/>.</summary>
    public string? UtilityModelId { get; init; }

    /// <summary>Auto-approve the built-in safe read-only commands (git status/diff/log, dotnet build/test) in trusted workspaces.</summary>
    public bool AutoApproveSafeCommands { get; init; }

    /// <summary>Last remembered window left coordinate.</summary>
    public double? WindowLeft { get; init; }

    /// <summary>Last remembered window top coordinate.</summary>
    public double? WindowTop { get; init; }

    /// <summary>Last remembered window width.</summary>
    public double? WindowWidth { get; init; }

    /// <summary>Last remembered window height.</summary>
    public double? WindowHeight { get; init; }

    /// <summary>Last remembered window state (Normal or Maximized).</summary>
    public string? WindowState { get; init; }
}
