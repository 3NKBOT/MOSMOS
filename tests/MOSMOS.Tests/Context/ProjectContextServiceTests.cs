using MOSMOS.Context;
using MOSMOS.Memory;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Context;

public sealed class ProjectContextServiceTests
{
    [Fact]
    public async Task PlansAndFactsSurviveNewServiceAndResumeOnlyTheirConversation()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "project");
        var storage = Path.Combine(temp.Path, "memory");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "Playlist.cs"), "public class Playlist { }");
        var first = new ProjectContextService(new JsonProjectMemoryStore(storage), new WorkspaceCodeIndex(),
            NullLogger<ProjectContextService>.Instance);
        var plan = await first.StartAsync(root, "chat-one", "Implement Playlist", default);
        Assert.Equal("in_progress", plan.State);
        await first.UpdateStepsAsync(root, "chat-one", [
            new PlanStep("Inspect Playlist", "completed"), new PlanStep("Implement playback", "pending")], default);
        await first.RememberAsync(root, "convention", "Playlist uses immutable tracks.", default);
        await first.FinishAsync(root, "chat-one", "interrupted", default);

        var reopened = new ProjectContextService(new JsonProjectMemoryStore(storage), new WorkspaceCodeIndex(),
            NullLogger<ProjectContextService>.Instance);
        var resumed = await reopened.StartAsync(root, "chat-one", "continue", default);
        Assert.Equal("Implement Playlist", resumed.Goal);
        Assert.Equal("completed", resumed.Steps[0].Status);
        Assert.Equal("pending", resumed.Steps[1].Status);
        var reference = await reopened.BuildReferenceAsync(root, resumed.Goal, default);
        Assert.Contains("Playlist.cs", reference);
        Assert.Contains("Playlist uses immutable tracks.", reference);
        Assert.Contains("Repository map:", reference);

        var separate = await reopened.StartAsync(root, "chat-two", "Add volume", default);
        Assert.Equal("Add volume", separate.Goal);
        Assert.Equal("Implement Playlist", (await reopened.GetPlanAsync(root, "chat-one", default)).Goal);
    }

    [Fact]
    public async Task SuccessfulRunWithUnfinishedStepsNeedsReview()
    {
        using var temp = new TempDirectory();
        var service = new ProjectContextService(new JsonProjectMemoryStore(Path.Combine(temp.Path, "memory")),
            new WorkspaceCodeIndex(), NullLogger<ProjectContextService>.Instance);
        await service.StartAsync(temp.Path, "chat", "Implement feature", default);
        await service.UpdateStepsAsync(temp.Path, "chat", [new PlanStep("Implement", "pending")], default);
        Assert.Equal("review_needed", (await service.FinishAsync(temp.Path, "chat", "completed", default)).State);
    }

    [Fact]
    public async Task StartCreatesEmptyTodoListAndFinishCompletesOnlyWhenEveryStepIsCompleted()
    {
        using var temp = new TempDirectory();
        var service = new ProjectContextService(new JsonProjectMemoryStore(Path.Combine(temp.Path, "memory")),
            new WorkspaceCodeIndex(), NullLogger<ProjectContextService>.Instance);
        var started = await service.StartAsync(temp.Path, "chat", "Implement feature", default);
        Assert.Equal("in_progress", started.State);
        Assert.Empty(started.Steps);
        Assert.Equal("Implement feature · in_progress", ProjectContextService.Format(started));

        await service.UpdateStepsAsync(temp.Path, "chat",
            [new PlanStep("Inspect", "completed"), new PlanStep("Implement", "in_progress")], default);
        var finished = await service.FinishAsync(temp.Path, "chat", "completed", default);
        Assert.Equal("review_needed", finished.State);

        await service.UpdateStepsAsync(temp.Path, "chat",
            [new PlanStep("Inspect", "completed"), new PlanStep("Implement", "completed")], default);
        Assert.Equal("completed", (await service.FinishAsync(temp.Path, "chat", "completed", default)).State);
    }

    [Fact]
    public async Task IgnoredNotesAreExcludedAndPinnedNotesAreInjectedFirst()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(root);
        var service = CreateService(Path.Combine(temp.Path, "memory"));

        await service.SaveNoteAsync(root, "normal", "Normal note.", pinned: false, ignored: false, default);
        await service.SaveNoteAsync(root, "pinned", "Pinned note.", pinned: true, ignored: false, default);
        await service.SaveNoteAsync(root, "ignored", "Secret ignored note about Playlist.", pinned: false, ignored: true, default);

        var result = await service.BuildReferenceResultAsync(root, "Playlist", default);

        Assert.DoesNotContain("Secret ignored note", result.Text, StringComparison.Ordinal);
        Assert.Contains("Pinned note.", result.Text, StringComparison.Ordinal);
        Assert.Contains("Normal note.", result.Text, StringComparison.Ordinal);
        Assert.True(
            result.Text.IndexOf("Pinned note.", StringComparison.Ordinal) <
            result.Text.IndexOf("Normal note.", StringComparison.Ordinal));
        Assert.Equal(2, result.NotesIncluded);
        Assert.Equal(0, result.NotesOmitted);
        Assert.Equal(1, result.PinnedNotesIncluded);
        Assert.Equal(1, result.IgnoredNotes);
        Assert.Equal(result.Text.Length, result.CharactersUsed);
        Assert.True(result.CharactersUsed <= result.CharacterBudget);
        Assert.True(result.ApproximateTokens > 0);
    }

    [Fact]
    public async Task PinProtectsNoteWhenCharacterBudgetIsTight()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(root);
        var service = CreateService(Path.Combine(temp.Path, "memory"));
        await service.SaveNoteAsync(root, "pinned", new string('p', 70), pinned: true, ignored: false, default);
        await service.SaveNoteAsync(root, "normal", new string('n', 30), pinned: false, ignored: false, default);

        var result = await service.BuildReferenceResultAsync(root, string.Empty, default,
            new ProjectContextOptions { CharacterBudget = 120, MaxNoteCharacters = 100, MaxRepositoryMapCharacters = 0, MaxCodeReferences = 0 });

        Assert.Contains("ppp", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("nnn", result.Text, StringComparison.Ordinal);
        Assert.Equal(1, result.NotesIncluded);
        Assert.Equal(1, result.NotesOmitted);
        Assert.Equal(1, result.PinnedNotesIncluded);
        Assert.True(result.Text.Length <= 120);
    }

    [Fact]
    public async Task ReferenceBudgetIsAHardLimitAndReportsOmittedNotesAndCode()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "Playlist.cs"), "public class Playlist { public void Play() { } }");
        var service = CreateService(Path.Combine(temp.Path, "memory"));
        for (var index = 1; index <= 4; index++)
        {
            await service.SaveNoteAsync(root, $"note-{index}", new string('x', 120), pinned: false, ignored: false, default);
        }

        var result = await service.BuildReferenceResultAsync(root, "Playlist", default, new ProjectContextOptions
        {
            CharacterBudget = 220,
            MaxNoteCharacters = 120,
            MaxRepositoryMapCharacters = 200,
            MaxCodeReferences = 4,
            MaxCodeReferenceCharacters = 80,
        });

        Assert.Equal(220, result.CharacterBudget);
        Assert.Equal(result.Text.Length, result.CharactersUsed);
        Assert.True(result.CharactersUsed <= result.CharacterBudget);
        Assert.Equal(1, result.NotesIncluded);
        Assert.Equal(3, result.NotesOmitted);
        Assert.Equal(0, result.CodeReferencesIncluded);
        Assert.True(result.CodeReferencesOmitted > 0);
        Assert.True(result.RepositoryMapIncluded);
    }

    [Fact]
    public async Task NotesAndPlansCanBeManagedPinnedIgnoredAndForgotten()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(root);
        var service = CreateService(Path.Combine(temp.Path, "memory"));

        await service.SaveNoteAsync(root, "alpha", "First", pinned: true, ignored: false, default);
        await service.SaveNoteAsync(root, "beta", "Second", pinned: false, ignored: true, default);
        var notes = await service.ListNotesAsync(root, default);
        Assert.Equal(2, notes.Count);
        Assert.Equal("alpha", notes[0].Key);
        Assert.Contains(notes, note => note.Key == "beta" && note.Ignored);

        Assert.True(await service.SetNoteFlagsAsync(root, "beta", pinned: false, ignored: false, default));
        Assert.True(await service.ForgetNoteAsync(root, "alpha", default));
        var remaining = Assert.Single(await service.ListNotesAsync(root, default));
        Assert.Equal("beta", remaining.Key);
        Assert.False(remaining.Ignored);
        Assert.False(await service.SetNoteFlagsAsync(root, "missing", pinned: true, ignored: false, default));

        await service.StartAsync(root, "chat-one", "First task", default);
        await service.StartAsync(root, "chat-two", "Second task", default);
        var plans = await service.ListPlansAsync(root, default);
        Assert.Equal(2, plans.Count);
        Assert.Contains(plans, plan => plan.SessionId == "chat-one" && plan.Plan.Goal == "First task");
        Assert.True(await service.ForgetPlanAsync(root, "chat-one", default));
        Assert.Null(await service.GetPlanOrNullAsync(root, "chat-one", default));
        Assert.NotNull(await service.GetPlanOrNullAsync(root, "chat-two", default));
        Assert.Single(await service.ListPlansAsync(root, default));
    }

    [Fact]
    public async Task SaveNoteRejectsMissingOrOversizedFields()
    {
        using var temp = new TempDirectory();
        var service = CreateService(Path.Combine(temp.Path, "memory"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SaveNoteAsync(temp.Path, " ", "content", pinned: false, ignored: false, default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SaveNoteAsync(temp.Path, new string('k', 121), "content", pinned: false, ignored: false, default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SaveNoteAsync(temp.Path, "key", new string('c', 1501), pinned: false, ignored: false, default));
    }

    [Fact]
    public void OptionsFromSettingsUsesConfiguredBudgetWithinRange()
    {
        var options = ProjectContextOptions.FromSettings(
            AppSettingsDefaults.Create() with { ContextReferenceBudgetCharacters = 4200 });
        Assert.Equal(4200, options.CharacterBudget);
        Assert.Equal(ProjectContextOptions.DefaultMaxNotes, options.MaxNotes);

        var fallback = ProjectContextOptions.FromSettings(
            AppSettingsDefaults.Create() with { ContextReferenceBudgetCharacters = 10 });
        Assert.Equal(ProjectContextOptions.DefaultCharacterBudget, fallback.CharacterBudget);
    }

    private static ProjectContextService CreateService(string storage) =>
        new(new JsonProjectMemoryStore(storage), new WorkspaceCodeIndex(), NullLogger<ProjectContextService>.Instance);
}
