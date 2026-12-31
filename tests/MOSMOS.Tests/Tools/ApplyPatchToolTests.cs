using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Tests.Tools;

public sealed class ApplyPatchToolTests
{
    [Fact]
    public async Task ApplyPatch_AppliesEditsAcrossMultipleFilesAndReturnsDiffs()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("Program.cs"), "class A { }\n");
        await File.WriteAllTextAsync(host.WorkspacePath("Tests.cs"), "var x = 1;\n");
        Assert.True((await host.ReadAsync("Program.cs")).Success);
        Assert.True((await host.ReadAsync("Tests.cs")).Success);

        var result = await host.CallAsync("apply_patch", new
        {
            edits = new object[]
            {
                new { path = "Program.cs", old_text = "class A", new_text = "class B" },
                new { path = "Tests.cs", old_text = "var x = 1;", new_text = "var x = 2;" },
                new { path = "Program.cs", old_text = "class B { }", new_text = "class B { int y; }" },
            },
        });

        Assert.True(result.Success, result.Content);
        Assert.Equal("class B { int y; }\n", await File.ReadAllTextAsync(host.WorkspacePath("Program.cs")));
        Assert.Equal("var x = 2;\n", await File.ReadAllTextAsync(host.WorkspacePath("Tests.cs")));
        Assert.Contains("Applied 3 edit(s) across 2 file(s): Program.cs, Tests.cs.", result.Content, StringComparison.Ordinal);
        Assert.Contains("--- Edit #1: Program.cs ---", result.Content, StringComparison.Ordinal);
        Assert.Contains("--- Edit #2: Tests.cs ---", result.Content, StringComparison.Ordinal);
        Assert.Contains("--- Edit #3: Program.cs ---", result.Content, StringComparison.Ordinal);
        Assert.Equal(3, host.Changes.GetChanges(host.WorkspaceRoot).Count);
    }

    [Fact]
    public async Task ApplyPatch_StopsAtFirstFailureAndReportsAppliedAndRemainingEdits()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("a.txt"), "alpha\n");
        await File.WriteAllTextAsync(host.WorkspacePath("b.txt"), "beta\n");
        Assert.True((await host.ReadAsync("a.txt")).Success);
        Assert.True((await host.ReadAsync("b.txt")).Success);

        var partial = await host.CallAsync("apply_patch", new
        {
            edits = new object[]
            {
                new { path = "a.txt", old_text = "alpha", new_text = "ALPHA" },
                new { path = "b.txt", old_text = "missing-text", new_text = "x" },
                new { path = "b.txt", old_text = "beta", new_text = "BETA" },
            },
        });

        Assert.False(partial.Success);
        Assert.Equal("text_not_found", partial.ErrorCode);
        Assert.Contains("Edit #2 of 3 on 'b.txt' failed:", partial.Content, StringComparison.Ordinal);
        Assert.Contains("1 earlier edit(s) were already applied and remain in place:", partial.Content, StringComparison.Ordinal);
        Assert.Contains("--- Edit #1: a.txt ---", partial.Content, StringComparison.Ordinal);
        Assert.Contains("1 later edit(s) were not attempted", partial.Content, StringComparison.Ordinal);
        Assert.Equal("ALPHA\n", await File.ReadAllTextAsync(host.WorkspacePath("a.txt")));
        Assert.Equal("beta\n", await File.ReadAllTextAsync(host.WorkspacePath("b.txt")));

        var first = await host.CallAsync("apply_patch", new
        {
            edits = new object[]
            {
                new { path = "b.txt", old_text = "nope", new_text = "x" },
                new { path = "b.txt", old_text = "beta", new_text = "BETA" },
            },
        });

        Assert.False(first.Success);
        Assert.Equal("text_not_found", first.ErrorCode);
        Assert.Contains("No edits were applied.", first.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("already applied", first.Content, StringComparison.Ordinal);
        Assert.Equal("beta\n", await File.ReadAllTextAsync(host.WorkspacePath("b.txt")));
    }

    [Fact]
    public async Task ApplyPatch_ReplacesAllOccurrencesWhenAllowed()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("a.txt"), "one two one two one\n");
        Assert.True((await host.ReadAsync("a.txt")).Success);

        var notUnique = await host.CallAsync("apply_patch", new
        {
            edits = new[] { new { path = "a.txt", old_text = "one", new_text = "1" } },
        });
        Assert.False(notUnique.Success);
        Assert.Equal("text_not_unique", notUnique.ErrorCode);

        var replaced = await host.CallAsync("apply_patch", new
        {
            edits = new[] { new { path = "a.txt", old_text = "one", new_text = "1", replace_all = true } },
        });
        Assert.True(replaced.Success, replaced.Content);
        Assert.Equal("1 two 1 two 1\n", await File.ReadAllTextAsync(host.WorkspacePath("a.txt")));
    }

    [Fact]
    public async Task ApplyPatch_PrecheckBlocksDeniedProtectedAndEscapingLaterEditsWithoutApplyingEarlierOnes()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("a.txt"), "alpha\n");
        await File.WriteAllTextAsync(host.WorkspacePath("secret.cs"), "class Secret { }\n");
        var outside = Path.Combine(Path.GetDirectoryName(host.WorkspaceRoot)!, "outside.txt");
        await File.WriteAllTextAsync(outside, "outside\n");

        var denied = await host.CallAsync(
            "apply_patch",
            new
            {
                edits = new object[]
                {
                    new { path = "a.txt", old_text = "alpha", new_text = "ALPHA" },
                    new { path = "secret.cs", old_text = "Secret", new_text = "Hacked" },
                },
            },
            policy: new ToolPermissionPolicy
            {
                Rules = [new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "apply_patch", PathPattern = "secret.cs" }],
            });

        Assert.False(denied.Success);
        Assert.Equal("permission_rule_denied", denied.ErrorCode);
        Assert.Contains("No edits were applied.", denied.Content, StringComparison.Ordinal);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(host.WorkspacePath("a.txt")));
        Assert.Equal("class Secret { }\n", await File.ReadAllTextAsync(host.WorkspacePath("secret.cs")));

        var protectedResult = await host.CallAsync(
            "apply_patch",
            new
            {
                edits = new object[]
                {
                    new { path = "a.txt", old_text = "alpha", new_text = "ALPHA" },
                    new { path = "secret.cs", old_text = "Secret", new_text = "Hacked" },
                },
            },
            policy: new ToolPermissionPolicy { ProtectedPaths = ["secret.cs"] });

        Assert.False(protectedResult.Success);
        Assert.Equal("protected_path", protectedResult.ErrorCode);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(host.WorkspacePath("a.txt")));

        var escaping = await host.CallAsync("apply_patch", new
        {
            edits = new object[]
            {
                new { path = "a.txt", old_text = "alpha", new_text = "ALPHA" },
                new { path = "../outside.txt", old_text = "outside", new_text = "hacked" },
            },
        });

        Assert.False(escaping.Success);
        Assert.Equal("access_denied", escaping.ErrorCode);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(host.WorkspacePath("a.txt")));
        Assert.Equal("outside\n", await File.ReadAllTextAsync(outside));
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
    }

    [Fact]
    public async Task ApplyPatch_ReportsConflictWhenExpectedHashDoesNotMatch()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("a.txt"), "alpha\n");

        var result = await host.CallAsync("apply_patch", new
        {
            edits = new[]
            {
                new { path = "a.txt", old_text = "alpha", new_text = "ALPHA", expected_sha256 = new string('0', 64) },
            },
        });

        Assert.False(result.Success);
        Assert.Equal("conflict", result.ErrorCode);
        Assert.Contains("Edit #1 of 1 on 'a.txt' failed:", result.Content, StringComparison.Ordinal);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(host.WorkspacePath("a.txt")));

        var fresh = await host.CallAsync("apply_patch", new
        {
            edits = new[]
            {
                new
                {
                    path = "a.txt",
                    old_text = "alpha",
                    new_text = "ALPHA",
                    expected_sha256 = FileHashes.Sha256OfText("alpha\n"),
                },
            },
        });
        Assert.True(fresh.Success, fresh.Content);
        Assert.Equal("ALPHA\n", await File.ReadAllTextAsync(host.WorkspacePath("a.txt")));
    }

    [Fact]
    public async Task ApplyPatch_ValidatesArgumentShapeAndBounds()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("a.txt"), "alpha\n");

        var missing = await host.CallAsync("apply_patch", new { });
        var wrongType = await host.CallAsync("apply_patch", new { edits = "alpha" });
        var empty = await host.CallAsync("apply_patch", new { edits = Array.Empty<object>() });
        var tooMany = await host.CallAsync("apply_patch", new
        {
            edits = Enumerable.Range(0, 51)
                .Select(_ => new { path = "a.txt", old_text = "alpha", new_text = "ALPHA" })
                .ToArray(),
        });
        var notObject = await host.CallAsync("apply_patch", new { edits = new object[] { "alpha" } });
        var missingField = await host.CallAsync("apply_patch", new { edits = new[] { new { path = "a.txt", old_text = "alpha" } } });
        var unknownProperty = await host.CallAsync("apply_patch", new
        {
            edits = new[] { new { path = "a.txt", old_text = "alpha", new_text = "ALPHA", mode = "fast" } },
        });
        var nul = await host.CallAsync("apply_patch", new
        {
            edits = new[] { new { path = "a.txt", old_text = "alpha", new_text = "ALPHA\0" } },
        });
        var unknownRoot = await host.CallAsync("apply_patch", new
        {
            edits = new[] { new { path = "a.txt", old_text = "alpha", new_text = "ALPHA" } },
            dry_run = true,
        });
        var missingFile = await host.CallAsync("apply_patch", new
        {
            edits = new[] { new { path = "missing.txt", old_text = "alpha", new_text = "ALPHA" } },
        });

        foreach (var result in new[] { missing, wrongType, empty, tooMany, notObject, missingField, unknownProperty, nul, unknownRoot })
        {
            Assert.False(result.Success, result.Content);
            Assert.Equal("invalid_arguments", result.ErrorCode);
        }

        Assert.Contains("at least one edit", empty.Content, StringComparison.Ordinal);
        Assert.Contains("more than 50 edits", tooMany.Content, StringComparison.Ordinal);
        Assert.Contains("Edit #1", missingField.Content, StringComparison.Ordinal);
        Assert.Contains("NUL", nul.Content, StringComparison.Ordinal);
        Assert.False(missingFile.Success);
        Assert.Equal("not_found", missingFile.ErrorCode);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(host.WorkspacePath("a.txt")));
    }
}
