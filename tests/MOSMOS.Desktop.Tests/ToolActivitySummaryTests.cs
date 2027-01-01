using MOSMOS.Desktop.ViewModels;
using MOSMOS.Models;

namespace MOSMOS.Desktop.Tests;

[Collection("WpfVisualState")]
public sealed class ToolActivitySummaryTests
{
    private static ToolActivityViewModel CreateActivity(string key, string toolName, string argumentsJson) =>
        new(key, toolName, argumentsJson, iteration: 1);

    [Fact]
    public void Format_CombinesEditedFileAndCommandCount()
    {
        var activities = new[]
        {
            CreateActivity("edit", "edit_file", "{\"path\":\"src/MOSMOS.Desktop/MOSMOS.Desktop.csproj\"}"),
            CreateActivity("cmd-1", "run_command", "{\"command\":\"dotnet build\"}"),
            CreateActivity("cmd-2", "run_command", "{\"command\":\"dotnet test\"}"),
        };

        var summary = ToolActivitySummary.Format(activities, "en");

        Assert.Equal("Edited MOSMOS.Desktop.csproj · Ran 2 commands", summary);
    }

    [Fact]
    public void Format_UsesSingularCommandAndDeduplicatesEditedFiles()
    {
        var activities = new[]
        {
            CreateActivity("edit-1", "edit_file", "{\"path\":\"src/App.cs\"}"),
            CreateActivity("edit-2", "edit_file", "{\"path\":\"src/App.cs\"}"),
            CreateActivity("cmd", "run_command", "{\"command\":\"dotnet test\"}"),
        };

        var summary = ToolActivitySummary.Format(activities, "en");

        Assert.Equal("Edited App.cs · Ran 1 command", summary);
    }

    [Fact]
    public void Format_CountsMultipleEditedFiles()
    {
        var activities = new[]
        {
            CreateActivity("edit-1", "edit_file", "{\"path\":\"src/App.cs\"}"),
            CreateActivity("edit-2", "edit_file", "{\"path\":\"src/Program.cs\"}"),
        };

        var summary = ToolActivitySummary.Format(activities, "en");

        Assert.Equal("Edited 2 files", summary);
    }

    [Fact]
    public void Format_NamesDeletedFilesSeparately()
    {
        var activities = new[]
        {
            CreateActivity("delete", "delete_file", "{\"path\":\"src/Old.cs\"}"),
            CreateActivity("cmd", "run_command", "{\"command\":\"dotnet test\"}"),
        };

        var summary = ToolActivitySummary.Format(activities, "en");

        Assert.Equal("Deleted Old.cs · Ran 1 command", summary);
    }

    [Fact]
    public void Format_ShowsOtherToolsAlongsideEditedFile()
    {
        var activities = new List<ToolActivityViewModel>
        {
            CreateActivity("edit", "edit_file", "{\"path\":\"index.html\"}"),
        };
        for (var index = 0; index < 5; index++)
        {
            activities.Add(CreateActivity($"read-{index}", "read_file", "{\"path\":\"index.html\"}"));
        }

        activities.Add(CreateActivity("plan", "update_task_plan", "{}"));

        var summary = ToolActivitySummary.Format(activities, "en");

        Assert.Equal("Edited index.html · Used 6 tools", summary);
    }

    [Fact]
    public void Format_ShowsSingularOtherToolAlongsideEditedFile()
    {
        var activities = new[]
        {
            CreateActivity("edit", "edit_file", "{\"path\":\"index.html\"}"),
            CreateActivity("read", "read_file", "{\"path\":\"index.html\"}"),
        };

        var summary = ToolActivitySummary.Format(activities, "en");

        Assert.Equal("Edited index.html · Used 1 tool", summary);
    }

    [Fact]
    public void Format_FallsBackToToolCountForNonEditNonShellTools()
    {
        var activities = new[]
        {
            CreateActivity("read-1", "read_file", "{\"path\":\"src/App.cs\"}"),
            CreateActivity("read-2", "read_file", "{\"path\":\"src/Program.cs\"}"),
            CreateActivity("search", "search_code", "{\"query\":\"Main\"}"),
        };

        var summary = ToolActivitySummary.Format(activities, "en");

        Assert.Equal("Used 3 tools", summary);
    }

    [Fact]
    public void Format_UsesPlaceholderForUnnamedEditedFile()
    {
        var activities = new[] { CreateActivity("edit", "edit_file", "{}") };

        var summary = ToolActivitySummary.Format(activities, "en");

        Assert.Equal("Edited file", summary);
    }

    [Fact]
    public void Format_ReturnsEmptyForNoActivities()
    {
        Assert.Equal(string.Empty, ToolActivitySummary.Format([], "en"));
    }

    [Fact]
    public void Format_IsLocalized()
    {
        var activities = new[] { CreateActivity("cmd", "run_command", "{\"command\":\"dotnet test\"}") };

        var summary = ToolActivitySummary.Format(activities, "fr");

        Assert.Equal("1 commande exécutée", summary);
    }

    [Fact]
    public void FormatFailures_CountsFailedAndRejectedTools()
    {
        var failed = CreateActivity("cmd-1", "run_command", "{\"command\":\"dotnet build\"}");
        failed.Complete(ToolResult.Fail("build_failed", "Build failed."), TimeSpan.FromMilliseconds(10), 1);
        var rejected = CreateActivity("cmd-2", "run_command", "{\"command\":\"rm -rf\"}");
        rejected.Reject(ToolResult.Fail("rejected", "Not approved."), 1);
        var succeeded = CreateActivity("cmd-3", "run_command", "{\"command\":\"dotnet test\"}");
        succeeded.Complete(ToolResult.Ok("All tests passed."), TimeSpan.FromMilliseconds(10), 1);

        var text = ToolActivitySummary.FormatFailures([failed, rejected, succeeded], "en");

        Assert.Equal("2 failed", text);
    }

    [Fact]
    public void ChatMessage_SummarizesToolActivityAndUpdatesWhenToolsChange()
    {
        var message = new ChatMessageViewModel(ChatRole.Assistant, "Done", "footer");
        Assert.False(message.IsToolListExpanded);
        Assert.False(message.HasToolActivities);
        Assert.Equal(string.Empty, message.ToolSummaryText);

        var edit = CreateActivity("edit", "edit_file", "{\"path\":\"src/App.cs\"}");
        message.Activities.Add(edit);
        Assert.True(message.HasToolActivities);
        Assert.NotEmpty(message.ToolSummaryText);

        var command = CreateActivity("cmd", "run_command", "{\"command\":\"dotnet test\"}");
        message.Activities.Add(command);
        command.Reject(ToolResult.Fail("rejected", "Not approved."), 1);
        Assert.True(message.HasToolFailures);
        Assert.NotEmpty(message.ToolFailureText);

        message.IsToolListExpanded = true;
        Assert.True(message.IsToolListExpanded);

        message.Activities.Remove(edit);
        message.Activities.Remove(command);
        Assert.False(message.HasToolActivities);
        Assert.Equal(string.Empty, message.ToolSummaryText);
        Assert.False(message.HasToolFailures);
    }

    [Fact]
    public void ChatMessage_GroupsToolRowsSeparatelyFromTimeline()
    {
        var message = new ChatMessageViewModel(ChatRole.Assistant, string.Empty, "footer");
        var edit = CreateActivity("edit", "edit_file", "{\"path\":\"index.html\"}");
        message.Activities.Add(edit);
        message.AppendText("Checking the page.");

        var timelineItem = Assert.Single(message.Timeline);
        Assert.IsType<TextTraceViewModel>(timelineItem);
        Assert.Single(message.ToolActivities);
        Assert.Same(edit, message.ToolActivities[0]);

        var command = CreateActivity("cmd", "run_command", "{\"command\":\"dotnet test\"}");
        message.Activities.Add(command);
        Assert.Equal(2, message.ToolActivities.Count);
        Assert.Single(message.Timeline);

        message.Activities.Remove(edit);
        var remaining = Assert.Single(message.ToolActivities);
        Assert.Same(command, remaining);
        Assert.Single(message.Timeline);

        var todo = new TodoListTraceViewModel();
        message.Activities.Add(todo);
        Assert.Single(message.TodoActivities);
        Assert.Same(todo, message.TodoActivities[0]);
        Assert.Single(message.Timeline);
    }
}
