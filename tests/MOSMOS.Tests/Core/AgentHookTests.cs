using MOSMOS.Core.Agents;
using MOSMOS.Models;

namespace MOSMOS.Tests.Core;

public sealed class AgentHookTests
{
    [Fact]
    public void Parse_LoadsEventsMatchersAndTimeouts()
    {
        var warnings = new List<string>();
        var configuration = AgentHookLoader.Parse(
            """
            {
              "hooks": {
                "SessionStart": ["echo start"],
                "PreToolUse": [
                  { "matcher": "run_command", "command": "echo blocked", "timeoutSeconds": 12 },
                  { "command": "echo any" }
                ],
                "PostToolUse": [{ "matcher": "edit_file|write_file", "command": "echo check" }],
                "PreCompact": ["echo compact"],
                "Stop": [{ "command": "echo done", "timeoutSeconds": 500 }]
              }
            }
            """,
            warnings.Add);

        Assert.Empty(warnings);
        Assert.Equal(6, configuration.Hooks.Count);
        Assert.Equal(AgentHookEvent.SessionStart, configuration.Hooks[0].Event);
        Assert.Equal("echo start", configuration.Hooks[0].Command);
        var preToolUse = configuration.Hooks.Single(hook => hook.Matcher == "run_command");
        Assert.Equal(AgentHookEvent.PreToolUse, preToolUse.Event);
        Assert.Equal(12, preToolUse.TimeoutSeconds);
        Assert.Equal(30, configuration.Hooks.Single(hook => hook.Event == AgentHookEvent.Stop).TimeoutSeconds);
        Assert.Contains(configuration.Hooks, hook => hook.Event == AgentHookEvent.PostToolUse && hook.Matcher == "edit_file|write_file");
        Assert.Contains(configuration.Hooks, hook => hook.Event == AgentHookEvent.PreCompact);
    }

    [Fact]
    public void Parse_SkipsMalformedEntriesWithWarnings()
    {
        var warnings = new List<string>();
        var configuration = AgentHookLoader.Parse(
            """
            {
              "NotAnEvent": ["echo nope"],
              "PreToolUse": "not-an-array",
              "PostToolUse": [
                { "matcher": "edit_file" },
                "echo valid",
                42
              ]
            }
            """,
            warnings.Add);

        var hook = Assert.Single(configuration.Hooks);
        Assert.Equal(AgentHookEvent.PostToolUse, hook.Event);
        Assert.Equal("echo valid", hook.Command);
        Assert.True(warnings.Count >= 4);

        var invalid = AgentHookLoader.Parse("{ not json", warnings.Add);
        Assert.Empty(invalid.Hooks);
        Assert.Contains(warnings, warning => warning.Contains("not valid JSON", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadFromWorkspace_CombinesUserAndWorkspaceHooks()
    {
        using var temp = new TempDirectory();
        var workspace = Path.Combine(temp.Path, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, ".mosmos"));
        var userHooks = Path.Combine(temp.Path, "user-hooks.json");
        File.WriteAllText(userHooks, """{ "SessionStart": ["echo user-hook"] }""");
        File.WriteAllText(Path.Combine(workspace, ".mosmos", "hooks.json"), """{ "SessionStart": ["echo workspace-hook"] }""");

        var configuration = AgentHookLoader.LoadFromWorkspace(workspace, userHooks);

        Assert.Equal(2, configuration.Hooks.Count);
        Assert.Contains(configuration.Hooks, hook => hook.Command == "echo user-hook");
        Assert.Contains(configuration.Hooks, hook => hook.Command == "echo workspace-hook");

        var missing = AgentHookLoader.LoadFromWorkspace(workspace, Path.Combine(temp.Path, "missing.json"));
        Assert.Single(missing.Hooks);
        Assert.Same(AgentHookConfiguration.Empty.Hooks, AgentHookLoader.LoadFromWorkspace(null, null).Hooks);
    }

    [Fact]
    public async Task SessionStartHook_ReturnsStdoutAsAdditionalContext()
    {
        using var temp = new TempDirectory();
        var runner = Runner(("SessionStart", "echo session-context-line-here"));

        var outcome = await runner.RunSessionStartAsync("task-1", "session-1", temp.Path, "do it", CancellationToken.None);

        Assert.True(outcome.Allowed);
        Assert.Contains("session-context-line-here", outcome.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreToolUseHook_JsonDenyBlocksWithReason()
    {
        using var temp = new TempDirectory();
        var runner = Runner(("PreToolUse", """echo {"decision":"deny","reason":"blocked by policy"}"""));

        var outcome = await runner.RunPreToolUseAsync("task-1", "session-1", temp.Path, "write_file", "{}", CancellationToken.None);

        Assert.False(outcome.Allowed);
        Assert.Equal("blocked by policy", outcome.Reason);
    }

    [Fact]
    public async Task PreToolUseHook_MatcherLimitsBlockingToMatchingTools()
    {
        using var temp = new TempDirectory();
        var runner = Runner(("PreToolUse", """echo {"decision":"deny","reason":"no writes"}""", "edit_file|write_file"));

        var blocked = await runner.RunPreToolUseAsync("task-1", null, temp.Path, "write_file", "{}", CancellationToken.None);
        var allowed = await runner.RunPreToolUseAsync("task-1", null, temp.Path, "read_file", "{}", CancellationToken.None);

        Assert.False(blocked.Allowed);
        Assert.True(allowed.Allowed);
    }

    [Fact]
    public async Task PreToolUseHook_ExitCodeTwoBlocks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDirectory();
        var runner = Runner(("PreToolUse", "exit /b 2"));

        var outcome = await runner.RunPreToolUseAsync("task-1", null, temp.Path, "run_command", "{}", CancellationToken.None);

        Assert.False(outcome.Allowed);
        Assert.NotNull(outcome.Reason);
    }

    [Fact]
    public async Task PostToolUseHook_ReturnsCorrectiveFeedback()
    {
        using var temp = new TempDirectory();
        var runner = Runner(("PostToolUse", """echo {"hookSpecificOutput":{"additionalContext":"add a unit test for this edit"}}"""));

        var feedback = await runner.RunPostToolUseAsync(
            "task-1",
            null,
            temp.Path,
            "edit_file",
            "{}",
            ToolResult.Ok("edited"),
            CancellationToken.None);

        Assert.Equal("add a unit test for this edit", feedback);

        var plain = Runner(("PostToolUse", "echo run-the-tests-next"));
        var plainFeedback = await plain.RunPostToolUseAsync(
            "task-1", null, temp.Path, "edit_file", "{}", ToolResult.Ok("edited"), CancellationToken.None);
        Assert.Equal("run-the-tests-next", plainFeedback);
    }

    [Fact]
    public async Task PreCompactHook_ReturnsNotes()
    {
        using var temp = new TempDirectory();
        var runner = Runner(("PreCompact", "echo keep-this-note"));

        var notes = await runner.RunPreCompactAsync("task-1", null, temp.Path, "automatic context compaction", CancellationToken.None);

        Assert.Equal("keep-this-note", notes);
    }

    [Fact]
    public async Task StopHook_RunsCommandInWorkspace()
    {
        using var temp = new TempDirectory();
        var runner = Runner(("Stop", "echo stopped-marker > stop-marker.txt"));

        await runner.RunStopAsync("task-1", null, temp.Path, "Completed", "final answer");

        var marker = Path.Combine(temp.Path, "stop-marker.txt");
        Assert.True(File.Exists(marker));
        Assert.Contains("stopped-marker", await File.ReadAllTextAsync(marker), StringComparison.Ordinal);
    }

    private static AgentHookRunner Runner((string Event, string Command) hook) =>
        Runner((hook.Event, hook.Command, (string?)null));

    private static AgentHookRunner Runner(params (string Event, string Command, string? Matcher)[] hooks)
    {
        var definitions = hooks
            .Select(hook => new AgentHookDefinition(
                Enum.Parse<AgentHookEvent>(hook.Event),
                hook.Command,
                hook.Matcher,
                TimeoutSeconds: 20))
            .ToArray();
        return new AgentHookRunner(new AgentHookConfiguration { Hooks = definitions });
    }
}
