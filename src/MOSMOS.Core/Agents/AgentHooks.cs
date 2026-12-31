using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

public enum AgentHookEvent
{
    SessionStart,
    PreToolUse,
    PostToolUse,
    PreCompact,
    Stop,
}

/// <summary>One configured lifecycle hook: a shell command run on a specific agent event with an optional tool-name matcher.</summary>
public sealed record AgentHookDefinition(AgentHookEvent Event, string Command, string? Matcher = null, int TimeoutSeconds = 30);

public sealed class AgentHookConfiguration
{
    public static AgentHookConfiguration Empty { get; } = new();

    public IReadOnlyList<AgentHookDefinition> Hooks { get; init; } = [];
}

/// <summary>Outcome of running one or more hooks for an event that can block or provide context.</summary>
public sealed record AgentHookOutcome(bool Allowed, string? Reason = null, string Output = "")
{
    public static AgentHookOutcome Allow(string output = "") => new(true, null, output);

    public static AgentHookOutcome Block(string reason) => new(false, reason, string.Empty);
}

/// <summary>
/// Loads hooks from user-level (~/.mosmos/hooks.json) and workspace (.mosmos/hooks.json) files. Malformed files or
/// entries are skipped with a warning so a broken hook never prevents the agent from running.
/// </summary>
public static class AgentHookLoader
{
    public const string WorkspaceRelativePath = ".mosmos/hooks.json";
    private const int MaximumHooks = 100;

    public static AgentHookConfiguration LoadFromWorkspace(string? workspaceRoot, string? userHooksPath, Action<string>? warn = null)
    {
        var hooks = new List<AgentHookDefinition>();
        if (!string.IsNullOrWhiteSpace(userHooksPath) && File.Exists(userHooksPath))
        {
            hooks.AddRange(LoadFile(userHooksPath, warn));
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var workspacePath = Path.Combine(workspaceRoot, ".mosmos", "hooks.json");
            if (File.Exists(workspacePath)
                && !string.Equals(Path.GetFullPath(workspacePath), Path.GetFullPath(userHooksPath ?? string.Empty), StringComparison.OrdinalIgnoreCase))
            {
                hooks.AddRange(LoadFile(workspacePath, warn));
            }
        }

        return hooks.Count == 0 ? AgentHookConfiguration.Empty : new AgentHookConfiguration { Hooks = hooks.Take(MaximumHooks).ToArray() };
    }

    public static AgentHookConfiguration Parse(string json, Action<string>? warn = null)
    {
        var hooks = new List<AgentHookDefinition>();
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                warn?.Invoke("Hooks file must contain a JSON object.");
                return AgentHookConfiguration.Empty;
            }

            var hooksRoot = document.RootElement.TryGetProperty("hooks", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : document.RootElement;

            foreach (var eventProperty in hooksRoot.EnumerateObject())
            {
                if (!Enum.TryParse<AgentHookEvent>(eventProperty.Name, ignoreCase: true, out var hookEvent)
                    || !Enum.IsDefined(hookEvent))
                {
                    if (!string.Equals(eventProperty.Name, "hooks", StringComparison.OrdinalIgnoreCase))
                    {
                        warn?.Invoke($"Unknown hook event '{eventProperty.Name}' was ignored.");
                    }

                    continue;
                }

                if (eventProperty.Value.ValueKind != JsonValueKind.Array)
                {
                    warn?.Invoke($"Hook event '{hookEvent}' must be an array.");
                    continue;
                }

                foreach (var entry in eventProperty.Value.EnumerateArray())
                {
                    var definition = ParseEntry(hookEvent, entry, warn);
                    if (definition is not null)
                    {
                        hooks.Add(definition);
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            warn?.Invoke($"Hooks file is not valid JSON: {ex.Message}");
            return AgentHookConfiguration.Empty;
        }

        return hooks.Count == 0 ? AgentHookConfiguration.Empty : new AgentHookConfiguration { Hooks = hooks.Take(MaximumHooks).ToArray() };
    }

    private static List<AgentHookDefinition> LoadFile(string path, Action<string>? warn)
    {
        try
        {
            return Parse(File.ReadAllText(path), warn).Hooks.ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn?.Invoke($"Could not read hooks file '{path}': {ex.Message}");
            return [];
        }
    }

    private static AgentHookDefinition? ParseEntry(AgentHookEvent hookEvent, JsonElement entry, Action<string>? warn)
    {
        if (entry.ValueKind == JsonValueKind.String)
        {
            var text = entry.GetString()?.Trim();
            return string.IsNullOrEmpty(text) ? null : new AgentHookDefinition(hookEvent, text);
        }

        if (entry.ValueKind != JsonValueKind.Object)
        {
            warn?.Invoke($"Hook entry for '{hookEvent}' must be an object or a command string.");
            return null;
        }

        var command = TryGetString(entry, "command")?.Trim();
        if (string.IsNullOrEmpty(command))
        {
            warn?.Invoke($"Hook entry for '{hookEvent}' is missing a non-empty 'command'.");
            return null;
        }

        var matcher = TryGetString(entry, "matcher");
        var timeout = 30;
        if (entry.TryGetProperty("timeoutSeconds", out var timeoutProperty)
            && timeoutProperty.ValueKind == JsonValueKind.Number
            && timeoutProperty.TryGetInt32(out var configured)
            && configured is >= 1 and <= 120)
        {
            timeout = configured;
        }

        return new AgentHookDefinition(hookEvent, command, string.IsNullOrWhiteSpace(matcher) ? null : matcher.Trim(), timeout);
    }

    private static string? TryGetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
}

/// <summary>
/// Runs configured lifecycle hooks for one agent task. Hook processes receive a JSON payload on stdin and their
/// stdout/stderr is bounded and captured; exit code 2 or a JSON {"decision":"deny"|"block"} blocks PreToolUse and
/// provides corrective feedback for PostToolUse. Hook output is never written to tool spools or compaction logs.
/// </summary>
public sealed class AgentHookRunner(AgentHookConfiguration configuration, Action<string>? warn = null)
{
    private const int MaxOutputCharacters = 16_000;

    private readonly IReadOnlyList<AgentHookDefinition> _hooks = configuration?.Hooks ?? [];

    public bool HasAny => _hooks.Count > 0;

    public bool HasToolHooks => _hooks.Any(hook => hook.Event is AgentHookEvent.PreToolUse or AgentHookEvent.PostToolUse);

    public async Task<AgentHookOutcome> RunSessionStartAsync(
        string taskId, string? sessionId, string workspaceRoot, string userRequest, CancellationToken cancellationToken)
    {
        var hooks = Matching(AgentHookEvent.SessionStart, matchValue: null);
        if (hooks.Count == 0)
        {
            return AgentHookOutcome.Allow();
        }

        var payload = BuildPayload("SessionStart", taskId, sessionId, workspaceRoot, new Dictionary<string, object?>
        {
            ["user_request"] = Clip(userRequest, 2000),
        });
        var output = new StringBuilder();
        foreach (var hook in hooks)
        {
            var run = await ExecuteAsync(hook, payload, workspaceRoot, cancellationToken).ConfigureAwait(false);
            var parsed = ParseOutput(run.StdOut);
            var text = FirstNonEmpty(parsed.AdditionalContext, parsed.Decision == "deny" || parsed.Decision == "block" ? null : parsed.RawText);
            if (!string.IsNullOrWhiteSpace(text))
            {
                output.AppendLine(Clip(text, 4000));
            }

            if (!run.Succeeded)
            {
                warn?.Invoke($"SessionStart hook exited with code {run.ExitCode}{(string.IsNullOrWhiteSpace(run.StdErr) ? string.Empty : $": {Clip(run.StdErr.Trim(), 300)}")}");
            }
        }

        return AgentHookOutcome.Allow(output.ToString().TrimEnd());
    }

    public async Task<AgentHookOutcome> RunPreToolUseAsync(
        string taskId, string? sessionId, string workspaceRoot, string toolName, string? argumentsJson, CancellationToken cancellationToken)
    {
        var hooks = Matching(AgentHookEvent.PreToolUse, toolName);
        if (hooks.Count == 0)
        {
            return AgentHookOutcome.Allow();
        }

        var payload = BuildPayload("PreToolUse", taskId, sessionId, workspaceRoot, new Dictionary<string, object?>
        {
            ["tool_name"] = toolName,
            ["tool_arguments"] = TryParseJson(argumentsJson),
        });
        foreach (var hook in hooks)
        {
            var run = await ExecuteAsync(hook, payload, workspaceRoot, cancellationToken).ConfigureAwait(false);
            if (run.TimedOut)
            {
                warn?.Invoke($"PreToolUse hook timed out after {hook.TimeoutSeconds}s and was ignored.");
                continue;
            }

            var parsed = ParseOutput(run.StdOut);
            if (run.ExitCode == 2)
            {
                var reason = FirstNonEmpty(parsed.Reason, run.StdOut.Trim(), run.StdErr.Trim())
                    ?? $"Blocked by PreToolUse hook for '{toolName}'.";
                return AgentHookOutcome.Block(Clip(reason, 1000));
            }

            if (parsed.Decision is "deny" or "block")
            {
                var reason = FirstNonEmpty(parsed.Reason, parsed.RawText) ?? $"Blocked by PreToolUse hook for '{toolName}'.";
                return AgentHookOutcome.Block(Clip(reason, 1000));
            }

            if (!run.Succeeded && !string.IsNullOrWhiteSpace(run.StdErr))
            {
                warn?.Invoke($"PreToolUse hook for '{toolName}' exited with code {run.ExitCode}: {Clip(run.StdErr.Trim(), 300)}");
            }
        }

        return AgentHookOutcome.Allow();
    }

    public async Task<string?> RunPostToolUseAsync(
        string taskId, string? sessionId, string workspaceRoot, string toolName, string? argumentsJson,
        ToolResult result, CancellationToken cancellationToken)
    {
        var hooks = Matching(AgentHookEvent.PostToolUse, toolName);
        if (hooks.Count == 0)
        {
            return null;
        }

        var payload = BuildPayload("PostToolUse", taskId, sessionId, workspaceRoot, new Dictionary<string, object?>
        {
            ["tool_name"] = toolName,
            ["tool_arguments"] = TryParseJson(argumentsJson),
            ["tool_success"] = result.Success,
            ["tool_result"] = Clip(result.Success ? result.Content : result.ErrorMessage ?? result.Content, 4000),
        });
        var notes = new List<string>();
        foreach (var hook in hooks)
        {
            var run = await ExecuteAsync(hook, payload, workspaceRoot, cancellationToken).ConfigureAwait(false);
            if (run.TimedOut)
            {
                warn?.Invoke($"PostToolUse hook timed out after {hook.TimeoutSeconds}s and was ignored.");
                continue;
            }

            var parsed = ParseOutput(run.StdOut);
            string? note = null;
            if (run.ExitCode == 2)
            {
                note = FirstNonEmpty(parsed.Reason, run.StdErr.Trim(), run.StdOut.Trim());
            }
            else if (parsed.Decision == "block")
            {
                note = FirstNonEmpty(parsed.Reason, parsed.RawText);
            }
            else
            {
                note = FirstNonEmpty(parsed.AdditionalContext, parsed.Decision == "deny" ? parsed.Reason : null, parsed.RawText);
            }

            if (!string.IsNullOrWhiteSpace(note))
            {
                notes.Add(Clip(note.Trim(), 1500));
            }
        }

        return notes.Count == 0 ? null : string.Join("\n", notes);
    }

    public async Task<string?> RunPreCompactAsync(
        string taskId, string? sessionId, string workspaceRoot, string reason, CancellationToken cancellationToken)
    {
        var hooks = Matching(AgentHookEvent.PreCompact, matchValue: null);
        if (hooks.Count == 0)
        {
            return null;
        }

        var payload = BuildPayload("PreCompact", taskId, sessionId, workspaceRoot, new Dictionary<string, object?>
        {
            ["reason"] = reason,
        });
        var notes = new List<string>();
        foreach (var hook in hooks)
        {
            var run = await ExecuteAsync(hook, payload, workspaceRoot, cancellationToken).ConfigureAwait(false);
            if (run.TimedOut)
            {
                continue;
            }

            var parsed = ParseOutput(run.StdOut);
            var note = FirstNonEmpty(parsed.AdditionalContext, run.ExitCode == 2 ? run.StdErr.Trim() : null, parsed.RawText);
            if (!string.IsNullOrWhiteSpace(note))
            {
                notes.Add(Clip(note.Trim(), 1500));
            }
        }

        return notes.Count == 0 ? null : string.Join("\n", notes);
    }

    public async Task RunStopAsync(
        string taskId, string? sessionId, string workspaceRoot, string state, string finalResponse)
    {
        var hooks = Matching(AgentHookEvent.Stop, matchValue: null);
        if (hooks.Count == 0)
        {
            return;
        }

        var payload = BuildPayload("Stop", taskId, sessionId, workspaceRoot, new Dictionary<string, object?>
        {
            ["state"] = state,
            ["final_response"] = Clip(finalResponse, 4000),
        });
        foreach (var hook in hooks)
        {
            try
            {
                // Stop hooks are informational only; a short bounded timeout keeps task shutdown responsive.
                var bounded = hook with { TimeoutSeconds = Math.Min(hook.TimeoutSeconds, 10) };
                var run = await ExecuteAsync(bounded, payload, workspaceRoot, CancellationToken.None).ConfigureAwait(false);
                if (!run.Succeeded)
                {
                    warn?.Invoke($"Stop hook exited with code {run.ExitCode}.");
                }
            }
            catch (Exception ex)
            {
                warn?.Invoke($"Stop hook failed: {ex.Message}");
            }
        }
    }

    private List<AgentHookDefinition> Matching(AgentHookEvent hookEvent, string? matchValue)
    {
        var result = new List<AgentHookDefinition>();
        foreach (var hook in _hooks)
        {
            if (hook.Event != hookEvent)
            {
                continue;
            }

            if (matchValue is null || string.IsNullOrWhiteSpace(hook.Matcher) || hook.Matcher == "*")
            {
                result.Add(hook);
                continue;
            }

            try
            {
                if (Regex.IsMatch(matchValue, hook.Matcher, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)))
                {
                    result.Add(hook);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
            {
                warn?.Invoke($"Hook matcher '{hook.Matcher}' is not a valid regular expression: {ex.Message}");
            }
        }

        return result;
    }

    private static string BuildPayload(
        string eventName, string taskId, string? sessionId, string workspaceRoot, Dictionary<string, object?> extra)
    {
        var payload = new Dictionary<string, object?>
        {
            ["hook_event_name"] = eventName,
            ["task_id"] = taskId,
            ["session_id"] = sessionId,
            ["workspace_root"] = workspaceRoot,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        };
        foreach (var pair in extra)
        {
            payload[pair.Key] = pair.Value;
        }

        return JsonSerializer.Serialize(payload);
    }

    private async Task<HookProcessResult> ExecuteAsync(
        AgentHookDefinition hook, string payload, string? workspaceRoot, CancellationToken cancellationToken)
    {
        var isWindows = OperatingSystem.IsWindows();
        var startInfo = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/sh",
            Arguments = isWindows ? $"/d /s /c \"{hook.Command}\"" : $"-c \"{hook.Command.Replace("\"", "\\\"")}\"",
            WorkingDirectory = !string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot)
                ? workspaceRoot
                : Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var stdout = new BoundedText(MaxOutputCharacters);
        var stderr = new BoundedText(MaxOutputCharacters);
        var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) stdoutDone.TrySetResult();
            else stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) stderrDone.TrySetResult();
            else stderr.AppendLine(e.Data);
        };

        try
        {
            if (!process.Start())
            {
                return new HookProcessResult(-1, string.Empty, string.Empty, false, "The hook process could not be started.");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new HookProcessResult(-1, string.Empty, string.Empty, false, ex.Message);
        }

        try
        {
            await process.StandardInput.WriteAsync(payload).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // A hook that exits without reading stdin still runs and reports its exit code below.
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(hook.TimeoutSeconds, 1, 120)));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            await Task.WhenAny(Task.WhenAll(stdoutDone.Task, stderrDone.Task), Task.Delay(2000, cancellationToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            TryKill(process);
        }

        return new HookProcessResult(timedOut ? -1 : process.ExitCode, stdout.ToString(), stderr.ToString(), timedOut, null);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort cleanup of a timed-out hook process.
        }
    }

    private static ParsedHookOutput ParseOutput(string stdout)
    {
        var raw = stdout?.Trim() ?? string.Empty;
        if (raw.Length == 0)
        {
            return new ParsedHookOutput(null, null, null, null);
        }

        if (raw.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(raw);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var decision = GetString(root, "decision")?.Trim().ToLowerInvariant();
                    var reason = GetString(root, "reason") ?? GetString(root, "systemMessage");
                    string? additionalContext = null;
                    if (root.TryGetProperty("hookSpecificOutput", out var specific) && specific.ValueKind == JsonValueKind.Object)
                    {
                        additionalContext = GetString(specific, "additionalContext");
                    }

                    return new ParsedHookOutput(decision, reason, additionalContext, raw);
                }
            }
            catch (JsonException)
            {
                // Not JSON: treat the whole stdout as plain text feedback.
            }
        }

        return new ParsedHookOutput(null, null, null, raw);
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static JsonElement? TryParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static string Clip(string? value, int max)
    {
        var text = value ?? string.Empty;
        return text.Length <= max ? text : text[..max] + "…";
    }

    private sealed record ParsedHookOutput(string? Decision, string? Reason, string? AdditionalContext, string? RawText);

    private sealed record HookProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, string? Error)
    {
        public bool Succeeded => ExitCode == 0 && !TimedOut && Error is null;
    }

    private sealed class BoundedText(int maxCharacters)
    {
        private readonly StringBuilder _builder = new();
        private readonly object _lock = new();
        private bool _truncated;

        public void AppendLine(string line)
        {
            lock (_lock)
            {
                if (_truncated)
                {
                    return;
                }

                if (_builder.Length + line.Length + 1 > maxCharacters)
                {
                    _builder.Append(line.AsSpan(0, Math.Max(0, Math.Min(line.Length, maxCharacters - _builder.Length))));
                    _truncated = true;
                    return;
                }

                _builder.AppendLine(line);
            }
        }

        public override string ToString()
        {
            lock (_lock)
            {
                return _builder.ToString();
            }
        }
    }
}
