namespace MOSMOS.Models;

/// <summary>Action a matching tool permission rule applies.</summary>
public enum ToolPermissionAction
{
    Allow,
    Ask,
    Deny,
}

/// <summary>Final verdict for a single tool call before execution.</summary>
public enum ToolPermissionVerdict
{
    Allow,
    Ask,
    Deny,
}

/// <summary>
/// A persisted tool rule. <see cref="Tool"/> is a tool name, a wildcard pattern such as "mcp_*" or "desktop_*", or "*". <see cref="PathPattern"/> optionally limits the
/// rule to workspace-relative paths using "*" / "?" wildcards.
/// </summary>
public sealed record ToolPermissionRule
{
    public ToolPermissionAction Action { get; init; } = ToolPermissionAction.Ask;

    public string Tool { get; init; } = "*";

    public string? PathPattern { get; init; }
}

public sealed record ToolPermissionDecision(ToolPermissionVerdict Verdict, string Code = "permission", string? Reason = null)
{
    public static ToolPermissionDecision Allow(string code, string? reason = null) =>
        new(ToolPermissionVerdict.Allow, code, reason);

    public static ToolPermissionDecision Ask(string code, string? reason = null) =>
        new(ToolPermissionVerdict.Ask, code, reason);

    public static ToolPermissionDecision Deny(string code, string reason) =>
        new(ToolPermissionVerdict.Deny, code, reason);
}

/// <summary>Runtime snapshots of the persisted permission configuration plus the current run's mode and trust state.</summary>
public sealed record ToolPermissionPolicy
{
    public static ToolPermissionPolicy Default { get; } = new()
    {
        ProtectedPaths = AppSettingsDefaults.CreateDefaultProtectedPaths(),
    };

    /// <summary>Read-only / plan mode. Non plan-safe tools are denied before any approval prompt.</summary>
    public bool ReadOnly { get; init; }

    public bool RequireTrustedWorkspace { get; init; }

    public bool WorkspaceTrusted { get; init; } = true;

    public IReadOnlyList<ToolPermissionRule> Rules { get; init; } = [];

    public IReadOnlyList<string> AllowedCommands { get; init; } = [];

    public IReadOnlyList<string> DeniedCommands { get; init; } = [];

    public IReadOnlyList<string> ProtectedPaths { get; init; } = [];

    /// <summary>Auto-approve built-in safe read-only commands (git status/diff/log, dotnet build/test) in trusted workspaces.</summary>
    public bool AutoApproveSafeCommands { get; init; }

    public static ToolPermissionPolicy FromSettings(
        AppSettings settings,
        bool readOnly,
        bool workspaceTrusted,
        bool requireTrustedWorkspace)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new ToolPermissionPolicy
        {
            ReadOnly = readOnly,
            RequireTrustedWorkspace = requireTrustedWorkspace,
            WorkspaceTrusted = workspaceTrusted,
            Rules = (settings.ToolPermissionRules ?? []).ToArray(),
            AllowedCommands = (settings.AllowedCommands ?? []).ToArray(),
            DeniedCommands = (settings.DeniedCommands ?? []).ToArray(),
            ProtectedPaths = (settings.ProtectedPaths ?? []).ToArray(),
            AutoApproveSafeCommands = settings.AutoApproveSafeCommands,
        };
    }
}

/// <summary>Tool classifications shared by the evaluator and the agent loop.</summary>
public static class ToolPermissionCatalog
{
    private static readonly HashSet<string> PlanSafe = new(StringComparer.OrdinalIgnoreCase)
    {
        "list_files", "get_project_structure", "read_file", "get_file_info", "search_files",
        "read_symbol", "find_definition", "find_references", "code_diagnostics", "get_repo_map",
        "search_web", "read_webpage", "update_task_plan", "ask_user",
        "capture_screen", "list_windows", "get_ui_tree",
    };

    private static readonly HashSet<string> Editing = new(StringComparer.OrdinalIgnoreCase)
    {
        "create_file", "write_file", "edit_file", "replace_text", "apply_patch",
    };

    private static readonly HashSet<string> ComputerInput = new(StringComparer.OrdinalIgnoreCase)
    {
        "activate_window", "mouse_click", "type_text", "key_press",
    };

    private static readonly HashSet<string> AllowByDefault = new(StringComparer.OrdinalIgnoreCase)
    {
        "build_project", "run_tests", "delegate_subagents", "remember_project_fact",
        "job_output", "job_stop",
    };

    public static bool IsPlanSafe(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && PlanSafe.Contains(toolName.Trim());

    /// <summary>Tools that synthesize real mouse and keyboard input on the desktop and always require explicit approval.</summary>
    public static bool IsComputerInputTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && ComputerInput.Contains(toolName.Trim());

    public static bool IsEditingTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && Editing.Contains(toolName.Trim());

    public static bool IsDeleteTool(string? toolName) =>
        string.Equals(toolName?.Trim(), "delete_file", StringComparison.OrdinalIgnoreCase);

    public static bool IsCommandTool(string? toolName) =>
        string.Equals(toolName?.Trim(), "run_command", StringComparison.OrdinalIgnoreCase)
        || string.Equals(toolName?.Trim(), "job_start", StringComparison.OrdinalIgnoreCase);

    public static bool IsFileMutationTool(string? toolName) => IsEditingTool(toolName) || IsDeleteTool(toolName);

    public static bool IsAskUserTool(string? toolName) =>
        string.Equals(toolName?.Trim(), "ask_user", StringComparison.OrdinalIgnoreCase);

    /// <summary>Tools that manage their own approval prompts and can be pre-approved by the policy.</summary>
    public static bool IsSelfApproving(string? toolName) =>
        IsDeleteTool(toolName) || IsCommandTool(toolName) || IsAskUserTool(toolName);

    /// <summary>Read-only helpers allowed even in an untrusted workspace.</summary>
    public static bool CanRunWithoutTrust(string? toolName) =>
        IsPlanSafe(toolName) || string.Equals(toolName?.Trim(), "delegate_subagents", StringComparison.OrdinalIgnoreCase);

    public static bool RequiresApprovalByDefault(string? toolName)
    {
        var name = toolName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return true;
        }

        return !PlanSafe.Contains(name) && !AllowByDefault.Contains(name) && !Editing.Contains(name);
    }

    /// <summary>
    /// Matches the built-in safe command presets. Only the executable and its immediate subcommand are checked, so the
    /// command must still be shell-free (as enforced by the command parser) and run inside a trusted workspace.
    /// </summary>
    public static bool TryMatchSafePreset(string? commandName, string? commandLine, out string reason)
    {
        reason = string.Empty;
        var rawExecutable = commandName?.Trim().Trim('"') ?? string.Empty;
        // Presets require a bare executable name: a path such as ".\\tools\\git.exe" must not be auto-approved
        // merely because its file name matches a preset executable.
        if (rawExecutable.IndexOfAny(['/', '\\']) >= 0 || Path.IsPathRooted(rawExecutable))
        {
            return false;
        }

        var executable = rawExecutable;
        if (executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            executable = executable[..^4];
        }

        if (executable.Length == 0)
        {
            return false;
        }

        var line = commandLine?.Trim() ?? string.Empty;
        if (line.IndexOfAny(['&', '|', ';', '>', '<', '`', '\r', '\n']) >= 0)
        {
            return false;
        }

        var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return false;
        }

        var rawFirst = tokens[0].Trim('"');
        if (rawFirst.IndexOfAny(['/', '\\']) >= 0 || Path.IsPathRooted(rawFirst))
        {
            return false;
        }

        var first = rawFirst;
        if (first.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            first = first[..^4];
        }

        if (!string.Equals(first, executable, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (tokens.Length < 2)
        {
            return false;
        }

        // Arguments after the subcommand can redirect output or execute hooks/targets, so reject the
        // dangerous forms for every preset instead of only checking the first two tokens.
        foreach (var token in tokens.Skip(2))
        {
            var t = token.Trim('"');
            if (t.StartsWith("--output", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("-O", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("--ext-diff", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("--textconv", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("--open-files-in-pager", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("-p:", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("--property", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("-p=", StringComparison.OrdinalIgnoreCase)
                || t.Contains("CustomBeforeMicrosoftCommonTargets", StringComparison.OrdinalIgnoreCase)
                || t.Contains("CustomAfterMicrosoftCommonTargets", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var subcommand = tokens[1];
        foreach (var (presetExecutable, presetSubcommand) in AppSettingsDefaults.SafeCommandPresets)
        {
            if (string.Equals(executable, presetExecutable, StringComparison.OrdinalIgnoreCase)
                && string.Equals(subcommand, presetSubcommand, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Command '{executable} {subcommand}' is a built-in safe read-only command and runs without approval in a trusted workspace.";
                return true;
            }
        }

        return false;
    }
}

/// <summary>Pure permission evaluator applied before any local or MCP tool runs.</summary>
public static class ToolPermissionEvaluator
{
    public static ToolPermissionDecision Evaluate(
        ToolPermissionPolicy? policy,
        string? toolName,
        string? relativePath = null,
        string? commandName = null,
        string? commandLine = null)
    {
        policy ??= ToolPermissionPolicy.Default;
        var name = toolName?.Trim() ?? string.Empty;
        var path = NormalizeRelativePath(relativePath);

        if (policy.ReadOnly && !ToolPermissionCatalog.IsPlanSafe(name))
        {
            return ToolPermissionDecision.Deny(
                "read_only_restricted",
                $"Read-only mode does not allow '{name}'. Only read-only inspection and plan tools can run.");
        }

        if (policy.RequireTrustedWorkspace && !policy.WorkspaceTrusted && !ToolPermissionCatalog.CanRunWithoutTrust(name))
        {
            return ToolPermissionDecision.Deny(
                "workspace_untrusted",
                "This workspace is not trusted. Read-only inspection and plan mode still work; trust the workspace before editing files, deleting, or running commands (confirm at the prompt when sending, or add it under Settings > Permissions).");
        }

        var matchingRules = policy.Rules
            .Where(rule => rule is not null && RuleMatches(rule, name, path))
            .ToArray();

        if (matchingRules.Any(rule => rule.Action == ToolPermissionAction.Deny))
        {
            return ToolPermissionDecision.Deny(
                "permission_rule_denied",
                $"A tool permission rule denies '{name}'{(path is null ? string.Empty : $" for '{path}'")}.");
        }

        if (ToolPermissionCatalog.IsFileMutationTool(name)
            && path is not null
            && MatchesAnyPolicyPattern(policy.ProtectedPaths, path))
        {
            return ToolPermissionDecision.Deny(
                "protected_path",
                $"'{path}' is protected by the protected paths setting and cannot be modified or deleted.");
        }

        if (ToolPermissionCatalog.IsCommandTool(name))
        {
            var normalizedCommand = commandName?.Trim() ?? string.Empty;
            var normalizedLine = (commandLine ?? normalizedCommand).Trim();
            var (canonicalLine, canonicalCommand) = NormalizeCommandForMatching(normalizedCommand, normalizedLine);
            string[] candidates = [normalizedCommand, normalizedLine, canonicalCommand, canonicalLine];

            if (MatchesAnyCommandPattern(policy.DeniedCommands, candidates))
            {
                return ToolPermissionDecision.Deny(
                    "command_denied",
                    $"Command '{normalizedLine}' matches the denied commands list in Settings.");
            }

            if (matchingRules.Any(rule => rule.Action == ToolPermissionAction.Ask))
            {
                return ToolPermissionDecision.Ask(
                    "permission_rule_ask",
                    $"A tool permission rule requires approval for '{name}'.");
            }

            if (policy.AllowedCommands.Count > 0)
            {
                if (!MatchesAnyCommandPattern(policy.AllowedCommands, candidates))
                {
                    return ToolPermissionDecision.Deny(
                        "command_not_allowed",
                        $"Command '{normalizedLine}' is not in the allowed commands list in Settings.");
                }

                return ToolPermissionDecision.Allow("command_allowed", "Command matched the allowed commands list.");
            }

            if (policy.AutoApproveSafeCommands
                && policy.WorkspaceTrusted
                && ToolPermissionCatalog.TryMatchSafePreset(normalizedCommand, normalizedLine, out var safeReason))
            {
                return ToolPermissionDecision.Allow("safe_command", safeReason);
            }

            if (matchingRules.Any(rule => rule.Action == ToolPermissionAction.Allow))
            {
                return ToolPermissionDecision.Allow("permission_rule_allow", "Tool permission rule allows this command.");
            }

            return ToolPermissionDecision.Ask("approval_required", "Command execution requires approval.");
        }

        if (matchingRules.Any(rule => rule.Action == ToolPermissionAction.Ask))
        {
            return ToolPermissionDecision.Ask(
                "permission_rule_ask",
                $"A tool permission rule requires approval for '{name}'{(path is null ? string.Empty : $" on '{path}'")}.");
        }

        if (matchingRules.Any(rule => rule.Action == ToolPermissionAction.Allow))
        {
            return ToolPermissionDecision.Allow("permission_rule_allow", "Tool permission rule allows this call.");
        }

        return ToolPermissionCatalog.RequiresApprovalByDefault(name)
            ? ToolPermissionDecision.Ask("approval_required", $"Tool '{name}' requires approval.")
            : ToolPermissionDecision.Allow("allowed_by_default", "Tool is allowed by default.");
    }

    public static string? NormalizeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        // Win32 strips trailing spaces/dots from path segments, so ".git /config" must normalize to
        // ".git/config" before protected-path matching (keeping "." / ".." segments intact).
        var segments = normalized.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i].TrimEnd(' ');
            if (!string.Equals(segment, ".", StringComparison.Ordinal)
                && !string.Equals(segment, "..", StringComparison.Ordinal))
            {
                segment = segment.TrimEnd('.');
            }

            segments[i] = segment;
        }

        normalized = string.Join('/', segments.Where(segment => segment.Length > 0 || normalized.StartsWith('/')));
        return normalized.Length == 0 ? null : normalized;
    }

    private static bool RuleMatches(ToolPermissionRule rule, string toolName, string? path)
    {
        var ruleTool = rule.Tool?.Trim();
        if (string.IsNullOrEmpty(ruleTool))
        {
            return false;
        }

        if (ruleTool != "*" && (ruleTool.IndexOfAny(['*', '?']) >= 0
                ? !PermissionGlob.IsMatch(ruleTool, toolName)
                : !string.Equals(ruleTool, toolName, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var pattern = rule.PathPattern?.Trim();
        if (string.IsNullOrEmpty(pattern))
        {
            return true;
        }

        return path is not null && PathMatchesPolicyPattern(pattern, path);
    }

    private static bool MatchesAnyPolicyPattern(IReadOnlyList<string> patterns, string value) =>
        patterns.Any(pattern => PathMatchesPolicyPattern(pattern, value));

    private static bool PathMatchesPolicyPattern(string? pattern, string value)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        var trimmed = pattern.Trim();
        if (MatchesSinglePathPattern(trimmed, value))
        {
            return true;
        }

        // Workspace-relative patterns such as ".git/**" must also protect the matching suffix of an absolute
        // path outside the workspace (full file access in general chat), for example "C:/repo/.git/config".
        if (value.Length > 0 && (value[0] == '/' || value[0] == '\\' || (value.Length >= 2 && value[1] == ':')))
        {
            for (var index = 1; index < value.Length; index++)
            {
                if (value[index] == '/' && index + 1 < value.Length
                    && MatchesSinglePathPattern(trimmed, value[(index + 1)..]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesSinglePathPattern(string pattern, string value)
    {
        if (PermissionGlob.IsMatch(pattern, value))
        {
            return true;
        }

        // A trailing "/**" also protects the bare prefix itself (e.g. a ".git" worktree-pointer file).
        return pattern.EndsWith("/**", StringComparison.Ordinal)
            && PermissionGlob.IsMatch(pattern[..^3], value);
    }

    private static bool MatchesAnyCommandPattern(IReadOnlyList<string> patterns, IReadOnlyList<string> candidates) =>
        patterns.Any(pattern =>
        {
            var trimmed = pattern?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                return false;
            }

            return candidates.Any(candidate => candidate.Length > 0 && PermissionGlob.IsMatch(trimmed, candidate));
        });

    /// <summary>
    /// Builds a canonical command form for rule matching: quotes are stripped, whitespace collapsed to single
    /// spaces, and the first token is reduced to its bare executable name (directory and ".exe" removed), so
    /// deny rules like "git push*" cannot be evaded with quoting, extra spaces, or ".\\git.exe".
    /// </summary>
    private static (string Line, string CommandName) NormalizeCommandForMatching(string commandName, string commandLine)
    {
        var tokens = TokenizeCommandLine(commandLine);
        string canonicalName;
        if (tokens.Count > 0)
        {
            tokens[0] = BareExecutableName(tokens[0]);
            canonicalName = tokens[0];
        }
        else
        {
            canonicalName = BareExecutableName(commandName.Trim().Trim('"'));
        }

        return (string.Join(' ', tokens), canonicalName);
    }

    private static string BareExecutableName(string token)
    {
        var name = token.Trim().Trim('"');
        var separator = name.LastIndexOfAny(['/', '\\']);
        if (separator >= 0)
        {
            name = name[(separator + 1)..];
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name;
    }

    private static List<string> TokenizeCommandLine(string line)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var hasToken = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inSingle)
            {
                if (c == '\'')
                {
                    inSingle = false;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (inDouble)
            {
                if (c == '"')
                {
                    inDouble = false;
                }
                else if (c == '\\' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
                hasToken = true;
            }
            else if (c == '"')
            {
                inDouble = true;
                hasToken = true;
            }
            else if (c is ' ' or '\t' or '\r' or '\n')
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }

        if (hasToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}

/// <summary>Wildcard matching where "*" matches any characters (including "/" and spaces) and "?" matches one.</summary>
public static class PermissionGlob
{
    public static bool IsMatch(string pattern, string value)
    {
        if (pattern is null || value is null)
        {
            return false;
        }

        var p = pattern.Trim();
        var s = value;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var pIndex = 0;
        var sIndex = 0;
        var starIndex = -1;
        var matchIndex = 0;

        while (sIndex < s.Length)
        {
            if (pIndex < p.Length && (p[pIndex] == '?' || string.Equals(p[pIndex].ToString(), s[sIndex].ToString(), comparison)))
            {
                pIndex++;
                sIndex++;
            }
            else if (pIndex < p.Length && p[pIndex] == '*')
            {
                starIndex = pIndex++;
                matchIndex = sIndex;
            }
            else if (starIndex != -1)
            {
                pIndex = starIndex + 1;
                sIndex = ++matchIndex;
            }
            else
            {
                return false;
            }
        }

        while (pIndex < p.Length && p[pIndex] == '*')
        {
            pIndex++;
        }

        return pIndex == p.Length;
    }

    public static bool IsValidPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        var trimmed = pattern.Trim();
        return trimmed.Length <= 512 && !trimmed.Any(char.IsControl);
    }
}

/// <summary>Workspace trust checks against the persisted trusted workspace path list.</summary>
public static class WorkspaceTrustPolicy
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool IsTrusted(string? workspacePath, IEnumerable<string>? trustedPaths)
    {
        var normalized = TryNormalize(workspacePath);
        if (normalized is null || trustedPaths is null)
        {
            return false;
        }

        foreach (var trusted in trustedPaths)
        {
            var candidate = TryNormalize(trusted);
            if (candidate is not null && string.Equals(candidate, normalized, PathComparison))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> Add(IEnumerable<string>? trustedPaths, string workspacePath)
    {
        var normalized = TryNormalize(workspacePath);
        var result = Clean(trustedPaths).ToList();
        if (normalized is not null && !result.Any(path => string.Equals(path, normalized, PathComparison)))
        {
            result.Add(normalized);
        }

        return result;
    }

    public static IReadOnlyList<string> Remove(IEnumerable<string>? trustedPaths, string workspacePath)
    {
        var normalized = TryNormalize(workspacePath);
        return Clean(trustedPaths)
            .Where(path => normalized is null || !string.Equals(path, normalized, PathComparison))
            .ToArray();
    }

    public static string? TryNormalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var trimmedInput = path.Trim();
            if (!Path.IsPathFullyQualified(trimmedInput))
            {
                return null;
            }

            var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmedInput));
            return trimmed.Length == 0 ? null : trimmed;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Clean(IEnumerable<string>? paths)
    {
        if (paths is null)
        {
            yield break;
        }

        foreach (var path in paths)
        {
            var normalized = TryNormalize(path);
            if (normalized is not null)
            {
                yield return normalized;
            }
        }
    }
}

/// <summary>Session-only "always allow this command" grants. Cleared when the app exits or the workspace changes.</summary>
public sealed class SessionCommandApprovals
{
    private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _keys.Count;

    public bool IsApproved(string? workingDirectory, string? commandLine)
    {
        var key = BuildKey(workingDirectory, commandLine);
        if (key is null)
        {
            return false;
        }

        lock (_keys)
        {
            return _keys.Contains(key);
        }
    }

    public bool Remember(string? workingDirectory, string? commandLine)
    {
        var key = BuildKey(workingDirectory, commandLine);
        if (key is null)
        {
            return false;
        }

        lock (_keys)
        {
            return _keys.Add(key);
        }
    }

    public void Clear()
    {
        lock (_keys)
        {
            _keys.Clear();
        }
    }

    private static string? BuildKey(string? workingDirectory, string? commandLine)
    {
        var line = commandLine?.Trim();
        if (string.IsNullOrEmpty(line))
        {
            return null;
        }

        var directory = WorkspaceTrustPolicy.TryNormalize(workingDirectory) ?? (workingDirectory?.Trim() ?? string.Empty);
        return directory + "\n" + line;
    }
}
