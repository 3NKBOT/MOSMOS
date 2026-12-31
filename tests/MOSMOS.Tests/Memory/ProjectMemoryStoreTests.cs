using MOSMOS.Memory;
using MOSMOS.Tests.Tools;

namespace MOSMOS.Tests.Memory;

public sealed class ProjectMemoryStoreTests
{
    [Fact]
    public async Task RememberRecallAndForget_PersistsPerWorkspace()
    {
        using var memoryDir = new TempDirectory();
        using var workspaceDir = new TempDirectory();
        var store = new JsonProjectMemoryStore(memoryDir.Path);

        await store.RememberAsync(workspaceDir.Path, "architecture", "di-root", "App.xaml.cs is the composition root.");
        await store.RememberAsync(workspaceDir.Path, "convention", "testing", "Use xUnit with TempDirectory.");

        var recalled = await store.RecallAsync(workspaceDir.Path, query: "composition");
        Assert.Single(recalled);
        Assert.Equal("di-root", recalled[0].Key);

        var removed = await store.ForgetAsync(workspaceDir.Path, "di-root");
        Assert.True(removed);

        var afterForget = await store.RecallAsync(workspaceDir.Path);
        Assert.Single(afterForget);
        Assert.Equal("testing", afterForget[0].Key);
        Assert.Empty(Directory.GetFiles(memoryDir.Path, "*.tmp"));
    }

    [Fact]
    public async Task IgnoredEntriesAreExcludedFromRecallAndShownInList()
    {
        using var memoryDir = new TempDirectory();
        using var workspaceDir = new TempDirectory();
        var store = new JsonProjectMemoryStore(memoryDir.Path);

        await store.SaveAsync(workspaceDir.Path, "fact", "keep", "Visible note.", pinned: false, ignored: false);
        await store.SaveAsync(workspaceDir.Path, "fact", "skip", "Hidden note.", pinned: false, ignored: true);

        Assert.Empty(await store.RecallAsync(workspaceDir.Path, query: "Hidden"));
        var recalled = await store.RecallAsync(workspaceDir.Path);
        var only = Assert.Single(recalled);
        Assert.Equal("keep", only.Key);

        var listed = await store.ListAsync(workspaceDir.Path, "fact");
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, entry => entry.Key == "skip" && entry.Ignored);
        Assert.Empty(Directory.GetFiles(memoryDir.Path, "*.tmp"));
    }

    [Fact]
    public async Task PinnedEntriesSortFirstAndFlagsSurviveContentUpdatesAndReopen()
    {
        using var memoryDir = new TempDirectory();
        using var workspaceDir = new TempDirectory();
        var store = new JsonProjectMemoryStore(memoryDir.Path);

        await store.RememberAsync(workspaceDir.Path, "fact", "older", "First note.");
        await store.RememberAsync(workspaceDir.Path, "fact", "newer", "Second note.");
        Assert.True(await store.SetFlagsAsync(workspaceDir.Path, "fact", "older", pinned: true, ignored: false));

        var recalled = await store.RecallAsync(workspaceDir.Path);
        Assert.Equal("older", recalled[0].Key);

        await store.RememberAsync(workspaceDir.Path, "fact", "older", "Updated first note.");
        var reopened = new JsonProjectMemoryStore(memoryDir.Path);
        var listed = await reopened.ListAsync(workspaceDir.Path, "fact");
        var older = Assert.Single(listed, entry => entry.Key == "older");
        Assert.True(older.Pinned);
        Assert.False(older.Ignored);
        Assert.Equal("Updated first note.", older.Content);
        Assert.False(await reopened.SetFlagsAsync(workspaceDir.Path, "fact", "missing", pinned: true, ignored: false));
    }

    [Fact]
    public async Task RemoveAsyncScopesToCategoryAndLeavesOtherCategories()
    {
        using var memoryDir = new TempDirectory();
        using var workspaceDir = new TempDirectory();
        var store = new JsonProjectMemoryStore(memoryDir.Path);

        await store.SaveAsync(workspaceDir.Path, "fact", "same-key", "fact content", pinned: true, ignored: false);
        await store.SaveAsync(workspaceDir.Path, "task-plan", "same-key", "plan content", pinned: false, ignored: false);

        Assert.False(await store.RemoveAsync(workspaceDir.Path, "fact", "missing"));
        Assert.True(await store.RemoveAsync(workspaceDir.Path, "fact", "same-key"));

        Assert.Empty(await store.ListAsync(workspaceDir.Path, "fact"));
        var plan = Assert.Single(await store.ListAsync(workspaceDir.Path, "task-plan"));
        Assert.Equal("plan content", plan.Content);
    }
}
