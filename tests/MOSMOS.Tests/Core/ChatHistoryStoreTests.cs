using MOSMOS.Core.Services;

namespace MOSMOS.Tests.Core;

public sealed class ChatHistoryStoreTests
{
    [Fact]
    public void DeleteConversation_RemovesOnlyTheRequestedChat()
    {
        using var directory = new TempDirectory();
        var store = new ChatHistoryStore(directory.Path);
        store.Save([
            Conversation("first", "First chat", @"C:\work\Alpha", new DateTimeOffset(2026, 1, 2, 10, 0, 0, TimeSpan.Zero)),
            Conversation("second", "Second chat", @"C:\work\Beta", new DateTimeOffset(2026, 1, 2, 11, 0, 0, TimeSpan.Zero)),
        ]);

        Assert.True(store.DeleteConversation("first"));

        var remaining = Assert.Single(store.Load());
        Assert.Equal("second", remaining.Id);
        Assert.False(store.DeleteConversation("first"));
    }

    [Fact]
    public void DeleteConversationsForProject_RemovesMatchingPathCaseInsensitively()
    {
        using var directory = new TempDirectory();
        var store = new ChatHistoryStore(directory.Path);
        store.Save([
            Conversation("alpha-1", "Alpha one", @"C:\work\Alpha", DateTimeOffset.UtcNow),
            Conversation("alpha-2", "Alpha two", @"c:\WORK\alpha", DateTimeOffset.UtcNow),
            Conversation("beta-1", "Beta one", @"C:\work\Beta", DateTimeOffset.UtcNow),
            Conversation("general", "General", null, DateTimeOffset.UtcNow),
        ]);

        Assert.Equal(2, store.DeleteConversationsForProject(@"C:\work\ALPHA"));

        var remaining = store.Load();
        Assert.Equal(2, remaining.Count);
        Assert.Contains(remaining, item => item.Id == "beta-1");
        Assert.Contains(remaining, item => item.Id == "general");
        Assert.Equal(0, store.DeleteConversationsForProject(@"C:\work\Gamma"));
        Assert.Equal(0, store.DeleteConversationsForProject(null));
        Assert.Equal(0, store.DeleteConversationsForProject("  "));
    }

    [Fact]
    public void Projects_RoundTripAndStayIndependentFromChatDeletion()
    {
        using var directory = new TempDirectory();
        var store = new ChatHistoryStore(directory.Path);
        store.SaveProjects([@"C:\work\Alpha", @"C:\work\Beta"]);
        store.Save([Conversation("alpha-1", "Alpha one", @"C:\work\Alpha", DateTimeOffset.UtcNow)]);

        Assert.Equal(1, store.DeleteConversationsForProject(@"C:\work\Alpha"));

        Assert.Equal(new[] { @"C:\work\Alpha", @"C:\work\Beta" }, store.LoadProjects());
        Assert.Empty(store.Load());
    }

    [Fact]
    public void SetArchived_RoundTripsAndLeavesOtherChatsUntouched()
    {
        using var directory = new TempDirectory();
        var store = new ChatHistoryStore(directory.Path);
        store.Save([
            Conversation("alpha", "Alpha", @"C:\work\Alpha", DateTimeOffset.UtcNow),
            Conversation("beta", "Beta", @"C:\work\Alpha", DateTimeOffset.UtcNow),
        ]);

        Assert.False(store.SetArchived("missing", true));
        Assert.True(store.SetArchived("alpha", true));

        var loaded = store.Load();
        Assert.True(loaded.Single(item => item.Id == "alpha").IsArchived);
        Assert.False(loaded.Single(item => item.Id == "beta").IsArchived);

        Assert.True(store.SetArchived("alpha", false));
        Assert.False(store.Load().Single(item => item.Id == "alpha").IsArchived);
    }

    [Fact]
    public void ArchivedProjects_RoundTripIndependentlyFromProjects()
    {
        using var directory = new TempDirectory();
        var store = new ChatHistoryStore(directory.Path);
        Assert.Empty(store.LoadArchivedProjects());

        store.SaveProjects([@"C:\work\Alpha"]);
        store.SaveArchivedProjects([@"C:\work\Beta"]);

        Assert.Equal(new[] { @"C:\work\Alpha" }, store.LoadProjects());
        Assert.Equal(new[] { @"C:\work\Beta" }, store.LoadArchivedProjects());
    }

    [Fact]
    public void SaveAndLoad_PreservesChangeIdsForAssistantTurns()
    {
        using var directory = new TempDirectory();
        var store = new ChatHistoryStore(directory.Path);
        store.Save([
            new ChatHistoryConversation(
                "chat-1",
                "Fix build",
                DateTimeOffset.UtcNow,
                @"C:\work\Alpha",
                [new ChatHistoryMessage("Assistant", "Edited two files.", "footer", false) { ChangeIds = ["change-a", "change-b"] }]),
        ]);

        var loaded = Assert.Single(store.Load());
        var message = Assert.Single(loaded.Messages);
        Assert.Equal(new[] { "change-a", "change-b" }, message.ChangeIds);
    }

    [Fact]
    public void SaveAndLoad_PreservesUserTurnContextAttachmentsAndPlanMode()
    {
        using var directory = new TempDirectory();
        var store = new ChatHistoryStore(directory.Path);
        store.Save([
            new ChatHistoryConversation(
                "chat-plan",
                "Plan the change",
                DateTimeOffset.UtcNow,
                @"C:\work\Alpha",
                [
                    new ChatHistoryMessage("User", "Plan the change", string.Empty, false)
                    {
                        ContextContent = "Plan the change\n\nAttached README.md contents",
                        IncludedFiles = ["README.md", "src/App.cs"],
                        PlanMode = true,
                    },
                    new ChatHistoryMessage("Assistant", "Here is the plan.", "footer", false),
                ]),
        ]);

        var loaded = Assert.Single(store.Load());
        Assert.Equal(2, loaded.Messages.Count);
        var userTurn = loaded.Messages[0];
        Assert.Equal("Plan the change\n\nAttached README.md contents", userTurn.ContextContent);
        Assert.Equal(new[] { "README.md", "src/App.cs" }, userTurn.IncludedFiles);
        Assert.True(userTurn.PlanMode);
        var assistantTurn = loaded.Messages[1];
        Assert.Null(assistantTurn.ContextContent);
        Assert.Null(assistantTurn.IncludedFiles);
        Assert.False(assistantTurn.PlanMode);
    }

    private static ChatHistoryConversation Conversation(string id, string title, string? workspacePath, DateTimeOffset updatedAt) =>
        new(
            id,
            title,
            updatedAt,
            workspacePath,
            [new ChatHistoryMessage("User", $"Hello from {title}", string.Empty, false)]);
}
