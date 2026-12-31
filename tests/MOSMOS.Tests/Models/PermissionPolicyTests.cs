using MOSMOS.Core.Agents;
using MOSMOS.Models;

namespace MOSMOS.Tests.Models;

public sealed class PermissionPolicyTests
{
    private static ToolPermissionPolicy Policy(
        IReadOnlyList<ToolPermissionRule>? rules = null,
        IReadOnlyList<string>? allowed = null,
        IReadOnlyList<string>? denied = null,
        IReadOnlyList<string>? protectedPaths = null,
        bool readOnly = false,
        bool requireTrust = false,
        bool trusted = true) => new()
        {
            Rules = rules ?? [],
            AllowedCommands = allowed ?? [],
            DeniedCommands = denied ?? [],
            ProtectedPaths = protectedPaths ?? AppSettingsDefaults.CreateDefaultProtectedPaths(),
            ReadOnly = readOnly,
            RequireTrustedWorkspace = requireTrust,
            WorkspaceTrusted = trusted,
        };

    [Theory]
    [InlineData("read_file", "allowed_by_default")]
    [InlineData("list_files", "allowed_by_default")]
    [InlineData("create_file", "allowed_by_default")]
    [InlineData("write_file", "allowed_by_default")]
    [InlineData("edit_file", "allowed_by_default")]
    [InlineData("replace_text", "allowed_by_default")]
    [InlineData("build_project", "allowed_by_default")]
    [InlineData("run_tests", "allowed_by_default")]
    [InlineData("delete_file", "approval_required")]
    [InlineData("run_command", "approval_required")]
    [InlineData("capture_screen", "allowed_by_default")]
    [InlineData("list_windows", "allowed_by_default")]
    [InlineData("get_ui_tree", "allowed_by_default")]
    [InlineData("activate_window", "approval_required")]
    [InlineData("mouse_click", "approval_required")]
    [InlineData("type_text", "approval_required")]
    [InlineData("key_press", "approval_required")]
    [InlineData("ask_user", "allowed_by_default")]
    [InlineData("mcp_custom", "approval_required")]
    public void Evaluate_DefaultPolicy_UsesPerToolDefaults(string tool, string expectedCode)
    {
        var decision = ToolPermissionEvaluator.Evaluate(ToolPermissionPolicy.Default, tool);

        Assert.Equal(expectedCode, decision.Code);
    }

    [Fact]
    public void Evaluate_ReadOnly_AllowsDesktopObservationButDeniesDesktopInput()
    {
        var policy = Policy(readOnly: true);

        foreach (var observation in new[] { "capture_screen", "list_windows", "get_ui_tree" })
        {
            Assert.Equal(ToolPermissionVerdict.Allow, ToolPermissionEvaluator.Evaluate(policy, observation).Verdict);
        }

        foreach (var input in new[] { "activate_window", "mouse_click", "type_text", "key_press" })
        {
            var decision = ToolPermissionEvaluator.Evaluate(policy, input);
            Assert.Equal(ToolPermissionVerdict.Deny, decision.Verdict);
            Assert.Equal("read_only_restricted", decision.Code);
        }
    }

    [Fact]
    public void Evaluate_UntrustedWorkspace_DeniesDesktopInputButAllowsDesktopObservation()
    {
        var policy = Policy(requireTrust: true, trusted: false);

        Assert.Equal(ToolPermissionVerdict.Allow, ToolPermissionEvaluator.Evaluate(policy, "get_ui_tree").Verdict);
        foreach (var input in new[] { "activate_window", "mouse_click", "type_text", "key_press" })
        {
            var decision = ToolPermissionEvaluator.Evaluate(policy, input);
            Assert.Equal(ToolPermissionVerdict.Deny, decision.Verdict);
            Assert.Equal("workspace_untrusted", decision.Code);
        }
    }

    [Fact]
    public void Catalog_MarksOnlyDesktopInputToolsAsComputerInput()
    {
        foreach (var input in new[] { "activate_window", "mouse_click", "type_text", "key_press", " MOUSE_CLICK " })
        {
            Assert.True(ToolPermissionCatalog.IsComputerInputTool(input));
            Assert.False(ToolPermissionCatalog.IsSelfApproving(input));
            Assert.False(ToolPermissionCatalog.IsPlanSafe(input));
        }

        foreach (var other in new[] { "capture_screen", "list_windows", "get_ui_tree", "read_file", "run_command", "", null })
        {
            Assert.False(ToolPermissionCatalog.IsComputerInputTool(other));
        }
    }

    [Fact]
    public void Evaluate_ReadOnly_DeniesNonPlanToolsAndAllowsInspection()
    {
        var policy = Policy(readOnly: true);

        var read = ToolPermissionEvaluator.Evaluate(policy, "read_file", "README.md");
        var search = ToolPermissionEvaluator.Evaluate(policy, "search_files");
        var plan = ToolPermissionEvaluator.Evaluate(policy, "update_task_plan");
        var edit = ToolPermissionEvaluator.Evaluate(policy, "write_file", "README.md");
        var delete = ToolPermissionEvaluator.Evaluate(policy, "delete_file", "README.md");
        var command = ToolPermissionEvaluator.Evaluate(policy, "run_command", commandName: "dotnet", commandLine: "dotnet build");
        var delegateTool = ToolPermissionEvaluator.Evaluate(policy, "delegate_subagents");

        Assert.Equal(ToolPermissionVerdict.Allow, read.Verdict);
        Assert.Equal(ToolPermissionVerdict.Allow, search.Verdict);
        Assert.Equal(ToolPermissionVerdict.Allow, plan.Verdict);
        Assert.Equal(ToolPermissionVerdict.Deny, edit.Verdict);
        Assert.Equal("read_only_restricted", edit.Code);
        Assert.Equal("read_only_restricted", delete.Code);
        Assert.Equal("read_only_restricted", command.Code);
        Assert.Equal("read_only_restricted", delegateTool.Code);
    }

    [Fact]
    public void Evaluate_UntrustedWorkspace_DeniesMutationsAndCommandsButAllowsReadOnlyInspectionAndDelegation()
    {
        var policy = Policy(requireTrust: true, trusted: false);

        var read = ToolPermissionEvaluator.Evaluate(policy, "read_file", "README.md");
        var delegateTool = ToolPermissionEvaluator.Evaluate(policy, "delegate_subagents");
        var edit = ToolPermissionEvaluator.Evaluate(policy, "create_file", "new.txt");
        var delete = ToolPermissionEvaluator.Evaluate(policy, "delete_file", "old.txt");
        var command = ToolPermissionEvaluator.Evaluate(policy, "run_command", commandName: "dotnet", commandLine: "dotnet build");
        var memory = ToolPermissionEvaluator.Evaluate(policy, "remember_project_fact");

        Assert.Equal(ToolPermissionVerdict.Allow, read.Verdict);
        Assert.Equal(ToolPermissionVerdict.Allow, delegateTool.Verdict);
        Assert.Equal(ToolPermissionVerdict.Deny, edit.Verdict);
        Assert.Equal("workspace_untrusted", edit.Code);
        Assert.Equal("workspace_untrusted", delete.Code);
        Assert.Equal("workspace_untrusted", command.Code);
        Assert.Equal("workspace_untrusted", memory.Code);
    }

    [Fact]
    public void Evaluate_TrustedWorkspace_AllowsEditingAgain()
    {
        var policy = Policy(requireTrust: true, trusted: true);

        var edit = ToolPermissionEvaluator.Evaluate(policy, "create_file", "new.txt");

        Assert.Equal(ToolPermissionVerdict.Allow, edit.Verdict);
        Assert.Equal("allowed_by_default", edit.Code);
    }

    [Fact]
    public void Evaluate_PathRules_MatchGlobsAndDenyWinsOverAllow()
    {
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "write_file", PathPattern = "src/**" },
            new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "write_file", PathPattern = "src/generated/**" },
            new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "*", PathPattern = "docs/private/**" },
        ]);

        var deniedBySpecific = ToolPermissionEvaluator.Evaluate(policy, "write_file", "src/app.cs");
        var deniedByDenyOverAllow = ToolPermissionEvaluator.Evaluate(policy, "write_file", "src/generated/api.cs");
        var deniedByWildcardTool = ToolPermissionEvaluator.Evaluate(policy, "read_file", "docs/private/notes.md");
        var allowedOutside = ToolPermissionEvaluator.Evaluate(policy, "write_file", "src2/app.cs");
        var allowedOtherTool = ToolPermissionEvaluator.Evaluate(policy, "create_file", "src/app.cs");

        Assert.Equal(ToolPermissionVerdict.Deny, deniedBySpecific.Verdict);
        Assert.Equal("permission_rule_denied", deniedBySpecific.Code);
        Assert.Equal(ToolPermissionVerdict.Deny, deniedByDenyOverAllow.Verdict);
        Assert.Equal("permission_rule_denied", deniedByWildcardTool.Code);
        Assert.Equal(ToolPermissionVerdict.Allow, allowedOutside.Verdict);
        Assert.Equal(ToolPermissionVerdict.Allow, allowedOtherTool.Verdict);
    }

    [Fact]
    public void Evaluate_PathRules_NormalizeBackslashesAndLeadingDotSlash()
    {
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "edit_file", PathPattern = "src/**" },
        ]);

        var backslash = ToolPermissionEvaluator.Evaluate(policy, "edit_file", @"src\components\App.cs");
        var dotSlash = ToolPermissionEvaluator.Evaluate(policy, "edit_file", "./src/App.cs");

        Assert.Equal("permission_rule_denied", backslash.Code);
        Assert.Equal("permission_rule_denied", dotSlash.Code);
    }

    [Fact]
    public void Evaluate_AskAndAllowRules_OverrideDefaults()
    {
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Ask, Tool = "create_file", PathPattern = "protected/**" },
            new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "delete_file", PathPattern = "temp/**" },
            new ToolPermissionRule { Action = ToolPermissionAction.Ask, Tool = "mcp_echo" },
        ]);

        var askEdit = ToolPermissionEvaluator.Evaluate(policy, "create_file", "protected/a.txt");
        var defaultEdit = ToolPermissionEvaluator.Evaluate(policy, "create_file", "normal/a.txt");
        var allowDelete = ToolPermissionEvaluator.Evaluate(policy, "delete_file", "temp/a.txt");
        var defaultDelete = ToolPermissionEvaluator.Evaluate(policy, "delete_file", "other/a.txt");
        var askMcp = ToolPermissionEvaluator.Evaluate(policy, "mcp_echo");

        Assert.Equal(ToolPermissionVerdict.Ask, askEdit.Verdict);
        Assert.Equal("permission_rule_ask", askEdit.Code);
        Assert.Equal(ToolPermissionVerdict.Allow, defaultEdit.Verdict);
        Assert.Equal(ToolPermissionVerdict.Allow, allowDelete.Verdict);
        Assert.Equal("permission_rule_allow", allowDelete.Code);
        Assert.Equal(ToolPermissionVerdict.Ask, defaultDelete.Verdict);
        Assert.Equal("approval_required", defaultDelete.Code);
        Assert.Equal("permission_rule_ask", askMcp.Code);
    }

    [Theory]
    [InlineData("create_file", ".git/config")]
    [InlineData("write_file", ".git/hooks/pre-commit")]
    [InlineData("edit_file", ".mosmos/state.json")]
    [InlineData("delete_file", ".mosmos/chats/one.json")]
    public void Evaluate_DefaultProtectedPaths_DenyFileMutations(string tool, string path)
    {
        var decision = ToolPermissionEvaluator.Evaluate(ToolPermissionPolicy.Default, tool, path);

        Assert.Equal(ToolPermissionVerdict.Deny, decision.Verdict);
        Assert.Equal("protected_path", decision.Code);
    }

    [Fact]
    public void Evaluate_ProtectedPaths_DoNotBlockReadsOrSimilarlyNamedFiles()
    {
        var allowedRead = ToolPermissionEvaluator.Evaluate(ToolPermissionPolicy.Default, "read_file", ".git/config");
        var allowedEdit = ToolPermissionEvaluator.Evaluate(ToolPermissionPolicy.Default, "write_file", ".gitignore");
        var allowedOther = ToolPermissionEvaluator.Evaluate(ToolPermissionPolicy.Default, "write_file", "src/app.cs");

        Assert.Equal(ToolPermissionVerdict.Allow, allowedRead.Verdict);
        Assert.Equal(ToolPermissionVerdict.Allow, allowedEdit.Verdict);
        Assert.Equal(ToolPermissionVerdict.Allow, allowedOther.Verdict);
    }

    [Fact]
    public void Evaluate_CustomProtectedPaths_SupportWildcards()
    {
        var policy = Policy(protectedPaths: ["secrets/**", "**/*.pem"]);

        var secret = ToolPermissionEvaluator.Evaluate(policy, "create_file", "secrets/api.txt");
        var nestedPem = ToolPermissionEvaluator.Evaluate(policy, "write_file", "certs/server.pem");
        var normal = ToolPermissionEvaluator.Evaluate(policy, "write_file", "src/app.cs");

        Assert.Equal("protected_path", secret.Code);
        Assert.Equal("protected_path", nestedPem.Code);
        Assert.Equal(ToolPermissionVerdict.Allow, normal.Verdict);
    }

    [Fact]
    public void Evaluate_AllowedRule_CannotOverrideProtectedPath()
    {
        var policy = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "delete_file", PathPattern = ".git/**" },
        ]);

        var decision = ToolPermissionEvaluator.Evaluate(policy, "delete_file", ".git/config");

        Assert.Equal(ToolPermissionVerdict.Deny, decision.Verdict);
        Assert.Equal("protected_path", decision.Code);
    }

    [Fact]
    public void Evaluate_Commands_DeniedListMatchesNameOrFullLine()
    {
        var policy = Policy(denied: ["rm", "git push*"]);

        var byName = ToolPermissionEvaluator.Evaluate(policy, "run_command", commandName: "rm", commandLine: "rm -rf build");
        var byLine = ToolPermissionEvaluator.Evaluate(policy, "run_command", commandName: "git", commandLine: "git push origin main");
        var allowed = ToolPermissionEvaluator.Evaluate(policy, "run_command", commandName: "git", commandLine: "git status");

        Assert.Equal(ToolPermissionVerdict.Deny, byName.Verdict);
        Assert.Equal("command_denied", byName.Code);
        Assert.Equal("command_denied", byLine.Code);
        Assert.Equal(ToolPermissionVerdict.Ask, allowed.Verdict);
        Assert.Equal("approval_required", allowed.Code);
    }

    [Fact]
    public void Evaluate_Commands_AllowListRequiresMatchAndSkipsApproval()
    {
        var policy = Policy(allowed: ["dotnet build*", "git status"]);

        var byLine = ToolPermissionEvaluator.Evaluate(policy, "run_command", commandName: "dotnet", commandLine: "dotnet build -c Debug");
        var exact = ToolPermissionEvaluator.Evaluate(policy, "run_command", commandName: "git", commandLine: "git status");
        var notAllowed = ToolPermissionEvaluator.Evaluate(policy, "run_command", commandName: "git", commandLine: "git clean -fdx");

        Assert.Equal(ToolPermissionVerdict.Allow, byLine.Verdict);
        Assert.Equal("command_allowed", byLine.Code);
        Assert.Equal(ToolPermissionVerdict.Allow, exact.Verdict);
        Assert.Equal(ToolPermissionVerdict.Deny, notAllowed.Verdict);
        Assert.Equal("command_not_allowed", notAllowed.Code);
    }

    [Fact]
    public void Evaluate_Commands_AskRuleOverridesAllowListAndDeniedListAlwaysWins()
    {
        var askPolicy = Policy(
            allowed: ["dotnet *"],
            rules: [new ToolPermissionRule { Action = ToolPermissionAction.Ask, Tool = "run_command" }]);
        var denyPolicy = Policy(
            denied: ["git push*"],
            rules: [new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "run_command" }]);

        var ask = ToolPermissionEvaluator.Evaluate(askPolicy, "run_command", commandName: "dotnet", commandLine: "dotnet build");
        var denied = ToolPermissionEvaluator.Evaluate(denyPolicy, "run_command", commandName: "git", commandLine: "git push origin main");

        Assert.Equal(ToolPermissionVerdict.Ask, ask.Verdict);
        Assert.Equal("permission_rule_ask", ask.Code);
        Assert.Equal(ToolPermissionVerdict.Deny, denied.Verdict);
        Assert.Equal("command_denied", denied.Code);
    }

    [Fact]
    public void FromSettings_CopiesConfiguredListsAndRuntimeState()
    {
        var settings = AppSettingsDefaults.Create() with
        {
            ToolPermissionRules = [new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "write_file", PathPattern = "src/**" }],
            AllowedCommands = ["dotnet build*"],
            DeniedCommands = ["rm *"],
            ProtectedPaths = [".git/**"],
        };

        var policy = ToolPermissionPolicy.FromSettings(settings, readOnly: true, workspaceTrusted: false, requireTrustedWorkspace: true);

        Assert.True(policy.ReadOnly);
        Assert.True(policy.RequireTrustedWorkspace);
        Assert.False(policy.WorkspaceTrusted);
        Assert.Equal("write_file", Assert.Single(policy.Rules).Tool);
        Assert.Equal(["dotnet build*"], policy.AllowedCommands);
        Assert.Equal(["rm *"], policy.DeniedCommands);
        Assert.Equal([".git/**"], policy.ProtectedPaths);
        Assert.False(policy.AutoApproveSafeCommands);

        var safePolicy = ToolPermissionPolicy.FromSettings(
            AppSettingsDefaults.Create() with { AutoApproveSafeCommands = true },
            readOnly: false,
            workspaceTrusted: true,
            requireTrustedWorkspace: true);
        Assert.True(safePolicy.AutoApproveSafeCommands);
    }

    [Fact]
    public void Evaluate_ToolRules_SupportWildcardToolNames()
    {
        var mcpDenied = Policy(rules: [new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "mcp_*" }]);
        Assert.Equal(ToolPermissionVerdict.Deny, ToolPermissionEvaluator.Evaluate(mcpDenied, "mcp_custom").Verdict);
        Assert.Equal("permission_rule_denied", ToolPermissionEvaluator.Evaluate(mcpDenied, "mcp_custom").Code);
        Assert.Equal(ToolPermissionVerdict.Allow, ToolPermissionEvaluator.Evaluate(mcpDenied, "read_file").Verdict);
        Assert.Equal("approval_required", ToolPermissionEvaluator.Evaluate(mcpDenied, "desktop_click").Code);

        var desktopAllowed = Policy(rules: [new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "desktop_*" }]);
        Assert.Equal(ToolPermissionVerdict.Allow, ToolPermissionEvaluator.Evaluate(desktopAllowed, "desktop_click").Verdict);
        Assert.Equal("permission_rule_allow", ToolPermissionEvaluator.Evaluate(desktopAllowed, "desktop_click").Code);
        Assert.Equal("approval_required", ToolPermissionEvaluator.Evaluate(desktopAllowed, "desktop").Code);
        Assert.Equal("approval_required", ToolPermissionEvaluator.Evaluate(desktopAllowed, "mcp_custom").Code);

        var wildcardAsk = Policy(rules: [new ToolPermissionRule { Action = ToolPermissionAction.Ask, Tool = "*" }]);
        var ask = ToolPermissionEvaluator.Evaluate(wildcardAsk, "read_file");
        Assert.Equal(ToolPermissionVerdict.Ask, ask.Verdict);
        Assert.Equal("permission_rule_ask", ask.Code);

        var scopedByPath = Policy(rules:
        [
            new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "mcp_*", PathPattern = "src/**" },
        ]);
        Assert.Equal(ToolPermissionVerdict.Allow, ToolPermissionEvaluator.Evaluate(scopedByPath, "mcp_custom", "src/App.cs").Verdict);
        Assert.Equal(ToolPermissionVerdict.Ask, ToolPermissionEvaluator.Evaluate(scopedByPath, "mcp_custom", "tests/AppTests.cs").Verdict);
        Assert.Equal(ToolPermissionVerdict.Ask, ToolPermissionEvaluator.Evaluate(scopedByPath, "mcp_custom").Verdict);
    }

    [Theory]
    [InlineData("run_command", "git", "git status")]
    [InlineData("run_command", "git", "git diff --stat")]
    [InlineData("run_command", "git", "git log --oneline -5")]
    [InlineData("run_command", "dotnet", "dotnet build")]
    [InlineData("run_command", "dotnet", "dotnet test -m:1")]
    [InlineData("run_command", "dotnet", "dotnet.exe test")]
    [InlineData("job_start", "git", "git status")]
    [InlineData("job_start", "dotnet", "dotnet build --no-restore")]
    public void Evaluate_SafeCommandPresets_AutoApproveInTrustedWorkspaces(string tool, string commandName, string commandLine)
    {
        var policy = Policy() with { AutoApproveSafeCommands = true };

        var decision = ToolPermissionEvaluator.Evaluate(policy, tool, commandName: commandName, commandLine: commandLine);

        Assert.Equal(ToolPermissionVerdict.Allow, decision.Verdict);
        Assert.Equal("safe_command", decision.Code);
    }

    [Theory]
    [InlineData("git push")]
    [InlineData("git commit -m test")]
    [InlineData("git")]
    [InlineData("dotnet run")]
    [InlineData("dotnet publish")]
    [InlineData("rm -rf src")]
    [InlineData("git status && rm -rf src")]
    [InlineData("git status; rm -rf src")]
    [InlineData("dotnet test | out-file x")]
    [InlineData("git log > log.txt")]
    public void Evaluate_SafeCommandPresets_DoNotMatchOtherCommandsOrShellSyntax(string commandLine)
    {
        var policy = Policy() with { AutoApproveSafeCommands = true };
        var tokens = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var decision = ToolPermissionEvaluator.Evaluate(policy, "run_command", commandName: tokens[0], commandLine: commandLine);

        Assert.Equal(ToolPermissionVerdict.Ask, decision.Verdict);
        Assert.Equal("approval_required", decision.Code);
    }

    [Fact]
    public void Evaluate_SafeCommandAutoApprove_RespectsTrustListsAndAskRules()
    {
        var enabled = Policy() with { AutoApproveSafeCommands = true };

        var disabled = Policy();
        Assert.Equal(ToolPermissionVerdict.Ask, ToolPermissionEvaluator.Evaluate(disabled, "run_command", commandName: "git", commandLine: "git status").Verdict);

        var untrusted = enabled with { RequireTrustedWorkspace = true, WorkspaceTrusted = false };
        Assert.Equal(ToolPermissionVerdict.Deny, ToolPermissionEvaluator.Evaluate(untrusted, "run_command", commandName: "git", commandLine: "git status").Verdict);

        var notTrusted = enabled with { WorkspaceTrusted = false };
        var notTrustedDecision = ToolPermissionEvaluator.Evaluate(notTrusted, "run_command", commandName: "git", commandLine: "git status");
        Assert.Equal(ToolPermissionVerdict.Ask, notTrustedDecision.Verdict);
        Assert.Equal("approval_required", notTrustedDecision.Code);

        var denied = enabled with { DeniedCommands = ["git status*"] };
        var deniedDecision = ToolPermissionEvaluator.Evaluate(denied, "run_command", commandName: "git", commandLine: "git status");
        Assert.Equal(ToolPermissionVerdict.Deny, deniedDecision.Verdict);
        Assert.Equal("command_denied", deniedDecision.Code);

        var askRule = enabled with { Rules = [new ToolPermissionRule { Action = ToolPermissionAction.Ask, Tool = "run_command" }] };
        var askDecision = ToolPermissionEvaluator.Evaluate(askRule, "run_command", commandName: "git", commandLine: "git status");
        Assert.Equal(ToolPermissionVerdict.Ask, askDecision.Verdict);
        Assert.Equal("permission_rule_ask", askDecision.Code);

        var allowList = enabled with { AllowedCommands = ["dotnet build*"] };
        var allowListDecision = ToolPermissionEvaluator.Evaluate(allowList, "run_command", commandName: "git", commandLine: "git status");
        Assert.Equal(ToolPermissionVerdict.Deny, allowListDecision.Verdict);
        Assert.Equal("command_not_allowed", allowListDecision.Code);
    }

    [Theory]
    [InlineData("*", "anything at all", true)]
    [InlineData("src/*", "src/App.cs", true)]
    [InlineData("src/**/App.cs", "src/deep/nested/App.cs", true)]
    [InlineData("*.cs", "src/App.cs", true)]
    [InlineData("git *", "git status --short", true)]
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "ac", false)]
    [InlineData(".git/**", ".gitignore", false)]
    [InlineData("src/*.cs", "src/App.cs.bak", false)]
    [InlineData("", "text", false)]
    public void PermissionGlob_MatchesWildcardPatterns(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, PermissionGlob.IsMatch(pattern, value));
    }

    [Fact]
    public void PermissionGlob_IsCaseInsensitiveOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(PermissionGlob.IsMatch("SRC/**", "src/App.cs"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("dotnet build*", true)]
    [InlineData("tab\there", false)]
    [InlineData("line\nbreak", false)]
    public void PermissionGlob_ValidatesPatterns(string? pattern, bool expected)
    {
        Assert.Equal(expected, PermissionGlob.IsValidPattern(pattern));
    }

    [Fact]
    public void PermissionGlob_RejectsPatternsLongerThan512Characters()
    {
        Assert.True(PermissionGlob.IsValidPattern(new string('a', 512)));
        Assert.False(PermissionGlob.IsValidPattern(new string('a', 513)));
    }

    [Fact]
    public void PermissionGlob_HandlesPathologicalPatternWithoutHanging()
    {
        var pattern = string.Concat(Enumerable.Repeat("*a", 200)) + "b";
        var value = new string('a', 400);

        var matched = PermissionGlob.IsMatch(pattern, value);

        Assert.False(matched);
    }

    [Fact]
    public void WorkspaceTrustPolicy_AddsNormalizesAndRemovesWorkspaces()
    {
        using var temp = new TempDirectory();
        var workspace = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(workspace);
        var withTrailing = workspace + Path.DirectorySeparatorChar;

        var added = WorkspaceTrustPolicy.Add([], withTrailing);
        var addedAgain = WorkspaceTrustPolicy.Add(added, workspace);
        var removed = WorkspaceTrustPolicy.Remove(added, withTrailing);

        Assert.Equal([Path.TrimEndingDirectorySeparator(workspace)], added);
        Assert.Single(addedAgain);
        Assert.True(WorkspaceTrustPolicy.IsTrusted(workspace, added));
        Assert.True(WorkspaceTrustPolicy.IsTrusted(withTrailing, added));
        Assert.Empty(removed);
        Assert.False(WorkspaceTrustPolicy.IsTrusted(workspace, removed));
    }

    [Fact]
    public void WorkspaceTrustPolicy_DoesNotTrustMissingRelativeOrSimilarPath()
    {
        using var temp = new TempDirectory();
        var workspace = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(workspace);

        Assert.Null(WorkspaceTrustPolicy.TryNormalize("relative\\folder"));
        Assert.Null(WorkspaceTrustPolicy.TryNormalize(""));
        Assert.False(WorkspaceTrustPolicy.IsTrusted("relative\\folder", [workspace]));
        Assert.False(WorkspaceTrustPolicy.IsTrusted(null, [workspace]));
        Assert.False(WorkspaceTrustPolicy.IsTrusted(workspace, null));
        Assert.False(WorkspaceTrustPolicy.IsTrusted(workspace, [Path.Combine(temp.Path, "project2")]));
        Assert.False(WorkspaceTrustPolicy.IsTrusted(workspace, [Path.Combine(workspace, "child")]));
    }

    [Fact]
    public void SessionCommandApprovals_KeysByWorkspaceAndExactCommandAndCanBeCleared()
    {
        using var temp = new TempDirectory();
        var first = Path.Combine(temp.Path, "first");
        var second = Path.Combine(temp.Path, "second");
        var approvals = new SessionCommandApprovals();

        Assert.False(approvals.Remember(first, "   "));
        Assert.False(approvals.IsApproved(first, null));
        Assert.True(approvals.Remember(first, " dotnet build "));
        Assert.Equal(1, approvals.Count);
        Assert.True(approvals.IsApproved(first + Path.DirectorySeparatorChar, "dotnet build"));
        Assert.False(approvals.IsApproved(first, "dotnet build -c Release"));
        Assert.False(approvals.IsApproved(second, "dotnet build"));

        approvals.Clear();

        Assert.Equal(0, approvals.Count);
        Assert.False(approvals.IsApproved(first, "dotnet build"));
    }

    [Fact]
    public void AgentExecutionContext_ForwardsPermissionPolicyToToolContext()
    {
        var policy = Policy(readOnly: true);

        var context = new AgentExecutionContext
        {
            TaskId = "task",
            WorkspaceRoot = "C:\\workspace",
            PermissionPolicy = policy,
        };

        Assert.Same(policy, context.ToToolContext().PermissionPolicy);
    }

    [Fact]
    public void AgentExecutionContext_AllowsReplacingPermissionPolicyForSubsequentToolContexts()
    {
        var initial = Policy(readOnly: true);
        var updated = Policy(denied: ["run_command"], requireTrust: true, trusted: false);

        var context = new AgentExecutionContext
        {
            TaskId = "task",
            WorkspaceRoot = "C:\\workspace",
            PermissionPolicy = initial,
        };

        context.PermissionPolicy = updated;

        Assert.Same(updated, context.ToToolContext().PermissionPolicy);
    }
}
