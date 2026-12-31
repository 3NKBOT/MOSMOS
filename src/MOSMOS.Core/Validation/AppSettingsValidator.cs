using MOSMOS.Models;

namespace MOSMOS.Core.Validation;

/// <summary>Single validation contract shared by settings persistence and the settings UI.</summary>
public static class AppSettingsValidator
{
    public const int MinimumTimeoutSeconds = 5;
    public const int MaximumTimeoutSeconds = 600;

    public static IReadOnlyList<string> Validate(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var issues = new List<string>();

        if (settings.Providers is null || settings.Providers.Count == 0)
        {
            issues.Add("At least one provider must be configured.");
            return issues;
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < settings.Providers.Count; index++)
        {
            var provider = settings.Providers[index];
            if (provider is null)
            {
                issues.Add($"Provider at position {index + 1} is empty.");
                continue;
            }

            var label = string.IsNullOrWhiteSpace(provider.DisplayName)
                ? (string.IsNullOrWhiteSpace(provider.Id) ? $"#{index + 1}" : provider.Id.Trim())
                : provider.DisplayName.Trim();

            if (string.IsNullOrWhiteSpace(provider.Id))
            {
                issues.Add($"Provider '{label}': an id is required.");
            }
            else if (!ids.Add(provider.Id.Trim()))
            {
                issues.Add($"Provider '{label}': the id '{provider.Id.Trim()}' is used more than once.");
            }

            if (string.IsNullOrWhiteSpace(provider.DisplayName))
            {
                issues.Add($"Provider '{label}': a display name is required.");
            }

            if (!IsValidBaseUrl(provider.BaseUrl))
            {
                issues.Add($"Provider '{label}': base URL must be an absolute http or https URL without a query string or fragment.");
            }

            if (provider.TimeoutSeconds < MinimumTimeoutSeconds || provider.TimeoutSeconds > MaximumTimeoutSeconds)
            {
                issues.Add($"Provider '{label}': timeout must be between {MinimumTimeoutSeconds} and {MaximumTimeoutSeconds} seconds.");
            }
            if (!Enum.IsDefined(provider.Kind))
            {
                issues.Add($"Provider '{label}': provider type is not supported.");
            }
            if (provider.ContextWindowTokens is <= 0)
            {
                issues.Add($"Provider '{label}': context capacity must be positive when specified.");
            }
            if (provider.MaxOutputTokens is <= 0 or > AppSettingsDefaults.MaximumMaxOutputTokens)
            {
                issues.Add($"Provider '{label}': max output tokens must be between 1 and {AppSettingsDefaults.MaximumMaxOutputTokens} when specified.");
            }
            else if (provider.MaxOutputTokens is { } maxOutput
                && provider.ContextWindowTokens is > 0 and var contextWindow
                && maxOutput >= contextWindow)
            {
                issues.Add($"Provider '{label}': max output tokens must be less than the context capacity ({contextWindow}).");
            }
            if (!AppSettingsDefaults.IsKnownReasoningEffort(provider.ReasoningEffort))
            {
                issues.Add($"Provider '{label}': reasoning effort must be blank, off, low, medium or high.");
            }
            if (!IsValidKeepAlive(provider.KeepAlive))
            {
                issues.Add($"Provider '{label}': keep-alive must be a number with an optional unit (for example 30m or -1).");
            }
        }

        if (double.IsNaN(settings.Temperature) || double.IsInfinity(settings.Temperature) || settings.Temperature < 0 || settings.Temperature > 2)
        {
            issues.Add("Temperature must be between 0 and 2.");
        }

        if (!AppSettingsDefaults.IsKnownTheme(settings.Theme))
        {
            issues.Add($"Theme must be one of: {string.Join(", ", AppSettingsDefaults.ThemeIds)}.");
        }

        if (!AppSettingsDefaults.IsKnownInterfaceFont(settings.InterfaceFont))
        {
            issues.Add($"Interface font must be one of: {string.Join(", ", AppSettingsDefaults.InterfaceFontIds)}.");
        }

        if (!AppSettingsDefaults.IsKnownConversationWidth(settings.ConversationWidth))
        {
            issues.Add($"Conversation width must be one of: {string.Join(", ", AppSettingsDefaults.ConversationWidthIds)}.");
        }

        if (!AppSettingsDefaults.IsKnownLanguage(settings.Language))
        {
            issues.Add($"Language must be one of: {string.Join(", ", AppSettingsDefaults.LanguageIds)}.");
        }

        if (!AppSettingsDefaults.IsKnownTextSize(settings.TextSize))
        {
            issues.Add($"Text size must be one of: {string.Join(", ", AppSettingsDefaults.TextSizeIds)}.");
        }

        if (!AppSettingsDefaults.IsKnownCodePreviewTheme(settings.CodePreviewTheme))
        {
            issues.Add($"Code preview theme must be one of: {string.Join(", ", AppSettingsDefaults.CodePreviewThemeIds)}.");
        }

        if (settings.AgentMaxIterations < AppSettingsDefaults.MinimumAgentMaxIterations ||
            settings.AgentMaxIterations > AppSettingsDefaults.MaximumAgentMaxIterations)
        {
            issues.Add($"Agent iterations must be 0 (unlimited) or between 1 and {AppSettingsDefaults.MaximumAgentMaxIterations}.");
        }

        if (settings.AgentMaxTotalTokens < AppSettingsDefaults.MinimumAgentMaxTotalTokens ||
            settings.AgentMaxTotalTokens > AppSettingsDefaults.MaximumAgentMaxTotalTokens)
        {
            issues.Add($"Agent token budget must be 0 (no limit) or between 1 and {AppSettingsDefaults.MaximumAgentMaxTotalTokens}.");
        }

        if (settings.SubagentConcurrency is < 1 or > 3)
            issues.Add("Subagent concurrency must be between 1 and 3.");

        if (settings.RequestRetries < AppSettingsDefaults.MinimumRequestRetries ||
            settings.RequestRetries > AppSettingsDefaults.MaximumRequestRetries)
        {
            issues.Add($"Request retries must be between {AppSettingsDefaults.MinimumRequestRetries} and {AppSettingsDefaults.MaximumRequestRetries}.");
        }

        if (settings.ContextReferenceBudgetCharacters < AppSettingsDefaults.MinimumContextReferenceBudgetCharacters ||
            settings.ContextReferenceBudgetCharacters > AppSettingsDefaults.MaximumContextReferenceBudgetCharacters)
        {
            issues.Add($"Context reference budget must be between {AppSettingsDefaults.MinimumContextReferenceBudgetCharacters} and {AppSettingsDefaults.MaximumContextReferenceBudgetCharacters} characters.");
        }

        var fallbackProviderId = settings.FallbackProviderId?.Trim();
        var fallbackModelId = settings.FallbackModelId?.Trim();
        if (!string.IsNullOrEmpty(fallbackProviderId) || !string.IsNullOrEmpty(fallbackModelId))
        {
            if (string.IsNullOrEmpty(fallbackProviderId) || string.IsNullOrEmpty(fallbackModelId))
            {
                issues.Add("Fallback model requires both a fallback provider id and a fallback model id.");
            }
            else if (!ids.Contains(fallbackProviderId))
            {
                issues.Add($"Fallback provider '{fallbackProviderId}' is not configured.");
            }
        }

        if (settings.CompactionTriggerPercent < AppSettingsDefaults.MinimumCompactionTriggerPercent ||
            settings.CompactionTriggerPercent > AppSettingsDefaults.MaximumCompactionTriggerPercent)
        {
            issues.Add($"Compaction trigger percent must be between {AppSettingsDefaults.MinimumCompactionTriggerPercent} and {AppSettingsDefaults.MaximumCompactionTriggerPercent}.");
        }

        if (settings.CompactionTargetPercent < AppSettingsDefaults.MinimumCompactionTargetPercent ||
            settings.CompactionTargetPercent > AppSettingsDefaults.MaximumCompactionTargetPercent)
        {
            issues.Add($"Compaction target percent must be between {AppSettingsDefaults.MinimumCompactionTargetPercent} and {AppSettingsDefaults.MaximumCompactionTargetPercent}.");
        }
        else if (settings.CompactionTargetPercent >= settings.CompactionTriggerPercent)
        {
            issues.Add("Compaction target percent must be lower than the compaction trigger percent.");
        }

        var utilityProviderId = settings.UtilityProviderId?.Trim();
        var utilityModelId = settings.UtilityModelId?.Trim();
        if (!string.IsNullOrEmpty(utilityProviderId) || !string.IsNullOrEmpty(utilityModelId))
        {
            if (string.IsNullOrEmpty(utilityProviderId) || string.IsNullOrEmpty(utilityModelId))
            {
                issues.Add("Utility model requires both a utility provider id and a utility model id.");
            }
            else if (!ids.Contains(utilityProviderId))
            {
                issues.Add($"Utility provider '{utilityProviderId}' is not configured.");
            }
        }

        var disabledTools = settings.DisabledTools ?? [];
        if (disabledTools.Count > MaximumPermissionEntries)
        {
            issues.Add($"Disabled tools cannot exceed {MaximumPermissionEntries} patterns.");
        }

        foreach (var pattern in disabledTools)
        {
            var trimmed = pattern?.Trim() ?? string.Empty;
            if (!PermissionGlob.IsValidPattern(trimmed) || trimmed.Length > 64 || trimmed.Any(ch => !char.IsLetterOrDigit(ch) && ch is not ('_' or '-' or '*' or '?')))
            {
                issues.Add($"Disabled tool pattern '{pattern}' must be a tool name or glob using letters, digits, '_', '-', '*' and '?'.");
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.McpServerUrl) && !IsValidBaseUrl(settings.McpServerUrl))
        {
            issues.Add("MCP server URL must be an absolute http or https URL without a query string or fragment.");
        }
        else if (settings.McpEnabled && string.IsNullOrWhiteSpace(settings.McpServerUrl))
        {
            issues.Add("MCP server URL is required when MCP tools are enabled.");
        }

        if (!AppSettingsDefaults.IsKnownWebSearchProvider(settings.WebSearchProvider))
        {
            issues.Add("Web search provider must be 'duckduckgo' or 'searxng'.");
        }
        else if (settings.InternetAccessEnabled &&
                 AppSettingsDefaults.IsSearxngWebSearchProvider(settings.WebSearchProvider) &&
                 !IsValidBaseUrl(settings.SearchEndpoint))
        {
            issues.Add("SearXNG base URL must be an absolute http or https URL without a query string or fragment.");
        }

        ValidatePermissionSettings(settings, issues);
        return issues;
    }

    private const int MaximumPermissionEntries = 200;

    private static void ValidatePermissionSettings(AppSettings settings, List<string> issues)
    {
        var rules = settings.ToolPermissionRules ?? [];
        if (rules.Count > MaximumPermissionEntries)
        {
            issues.Add($"Tool permission rules cannot exceed {MaximumPermissionEntries} entries.");
        }

        for (var index = 0; index < rules.Count; index++)
        {
            var rule = rules[index];
            var position = index + 1;
            if (rule is null)
            {
                issues.Add($"Tool permission rule #{position} is empty.");
                continue;
            }

            if (!Enum.IsDefined(rule.Action))
            {
                issues.Add($"Tool permission rule #{position}: action must be allow, ask, or deny.");
            }

            var tool = rule.Tool?.Trim() ?? string.Empty;
            if (tool != "*" && !IsValidRuleToolName(tool))
            {
                issues.Add($"Tool permission rule #{position}: tool must be '*', a tool name, a wildcard such as 'mcp_*', or an MCP tool name using letters, digits, '_', '-', '*' and '?'.");
            }

            if (!string.IsNullOrWhiteSpace(rule.PathPattern) && !IsValidWorkspaceGlob(rule.PathPattern))
            {
                issues.Add($"Tool permission rule #{position}: path pattern must be a relative workspace glob (no rooted path, drive, ':', or '..' segment) up to 512 characters.");
            }
        }

        ValidatePatternList(settings.DeniedCommands, "Denied command", issues);
        ValidatePatternList(settings.AllowedCommands, "Allowed command", issues);
        ValidateWorkspaceGlobList(settings.ProtectedPaths, "Protected path", issues);

        var trusted = settings.TrustedWorkspacePaths ?? [];
        if (trusted.Count > MaximumPermissionEntries)
        {
            issues.Add($"Trusted workspaces cannot exceed {MaximumPermissionEntries} entries.");
        }

        foreach (var path in trusted)
        {
            var trimmed = path?.Trim() ?? string.Empty;
            if (trimmed.Length == 0 || trimmed.Any(char.IsControl) || WorkspaceTrustPolicy.TryNormalize(trimmed) is null)
            {
                issues.Add("Each trusted workspace must be an absolute folder path without control characters.");
                break;
            }
        }
    }

    private static void ValidatePatternList(IEnumerable<string>? patterns, string label, List<string> issues)
    {
        var list = patterns?.ToList() ?? [];
        if (list.Count > MaximumPermissionEntries)
        {
            issues.Add($"{label} patterns cannot exceed {MaximumPermissionEntries} entries.");
        }

        foreach (var pattern in list)
        {
            if (!PermissionGlob.IsValidPattern(pattern))
            {
                issues.Add($"{label} pattern '{pattern}' must be 1-512 printable characters.");
                break;
            }
        }
    }

    private static void ValidateWorkspaceGlobList(IEnumerable<string>? patterns, string label, List<string> issues)
    {
        var list = patterns?.ToList() ?? [];
        if (list.Count > MaximumPermissionEntries)
        {
            issues.Add($"{label} patterns cannot exceed {MaximumPermissionEntries} entries.");
        }

        foreach (var pattern in list)
        {
            if (!IsValidWorkspaceGlob(pattern))
            {
                issues.Add($"{label} pattern '{pattern}' must be a relative workspace glob (no rooted path, drive, ':', or '..' segment) up to 512 characters.");
                break;
            }
        }
    }

    public static bool IsValidRuleToolName(string? value)
    {
        var tool = value?.Trim() ?? string.Empty;
        if (tool.Length is 0 or > 64)
        {
            return false;
        }

        foreach (var ch in tool)
        {
            if (!char.IsLetterOrDigit(ch) && ch is not ('_' or '-' or '*' or '?'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidWorkspaceGlob(string? value)
    {
        var pattern = value?.Trim() ?? string.Empty;
        if (pattern.Length is 0 or > 512 || pattern.Any(char.IsControl))
        {
            return false;
        }

        if (pattern.StartsWith('/') || pattern.StartsWith('\\') || pattern.Contains(':'))
        {
            return false;
        }

        var segments = pattern.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 && segments.All(segment => segment != "..");
    }

    public static bool IsValidKeepAlive(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var text = value.Trim();
        var index = text.StartsWith('-') ? 1 : 0;
        var digits = 0;
        var dots = 0;
        while (index < text.Length)
        {
            var current = text[index];
            if (char.IsAsciiDigit(current))
            {
                digits++;
            }
            else if (current == '.' && dots == 0)
            {
                dots++;
            }
            else
            {
                break;
            }

            index++;
        }

        if (digits == 0)
        {
            return false;
        }

        var unit = text[index..];
        return unit.Length == 0 || unit is "ns" or "us" or "µs" or "μs" or "ms" or "s" or "m" or "h";
    }

    public static bool IsValidBaseUrl(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(uri.Host)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment);
    }

    public static void ThrowIfInvalid(AppSettings settings, string parameterName = "settings")
    {
        var issues = Validate(settings);
        if (issues.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", issues), parameterName);
        }
    }
}
