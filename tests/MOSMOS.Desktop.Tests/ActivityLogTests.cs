using MOSMOS.Desktop.Services;
using MOSMOS.Desktop.ViewModels;
using MOSMOS.Models;

namespace MOSMOS.Desktop.Tests;

[Collection("WpfVisualState")]
public sealed class ActivityLogTests
{
    private static LocalizationService UseLanguage(string language)
    {
        var service = new LocalizationService();
        service.Apply(language);
        return service;
    }

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(8, "8s")]
    [InlineData(68, "1m 8s")]
    [InlineData(3600, "1h 0m 0s")]
    [InlineData(3725, "1h 2m 5s")]
    public void FormatDuration_UsesCompactUnits(int seconds, string expected)
    {
        Assert.Equal(expected, ChatMessageViewModel.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void ChatMessage_Streaming_StartsExpandedAndShowsRunningHeader()
    {
        UseLanguage("en");
        var message = new ChatMessageViewModel(ChatRole.Assistant, string.Empty, string.Empty, isStreaming: true);
        try
        {
            Assert.True(message.IsToolListExpanded);
            Assert.StartsWith("Running · ", message.ActivityHeaderText);
            Assert.EndsWith(message.RunDurationText, message.ActivityHeaderText);
            Assert.False(message.HasRunActivities);
        }
        finally
        {
            message.IsStreaming = false;
        }
    }

    [Fact]
    public void ChatMessage_CompletedHeader_UsesToolSummaryThenThoughtFallback()
    {
        UseLanguage("en");
        var message = new ChatMessageViewModel(ChatRole.Assistant, "Done", "footer");
        Assert.Equal("Thought", message.ActivityHeaderText);

        var command = new ToolActivityViewModel("cmd", "run_command", "{\"command\":\"dotnet test\"}", iteration: 1);
        message.Activities.Add(command);
        command.Complete(ToolResult.Ok("All tests passed."), TimeSpan.FromMilliseconds(10), 1);

        Assert.Equal(message.ToolSummaryText, message.ActivityHeaderText);
        Assert.NotEqual("Thought", message.ActivityHeaderText);
    }

    [Fact]
    public void ChatMessage_RunActivities_InterleaveThoughtsAndToolsChronologically()
    {
        var message = new ChatMessageViewModel(ChatRole.Assistant, string.Empty, "footer");
        var thought = message.AppendReasoning(1, "first thought");
        var tool = new ToolActivityViewModel("cmd", "run_command", "{\"command\":\"dotnet build\"}", iteration: 1);
        message.Activities.Add(tool);
        message.AppendText("Answer text.");
        message.AddSteering("Also check tests");
        var todo = message.GetOrCreateTodoList();

        Assert.Equal(2, message.RunActivities.Count);
        Assert.Same(thought, message.RunActivities[0]);
        Assert.Same(tool, message.RunActivities[1]);

        Assert.Contains(message.Timeline, item => item is TextTraceViewModel);
        Assert.DoesNotContain(message.Timeline, item => item is ThinkingTraceViewModel);
        Assert.DoesNotContain(message.Timeline, item => item is ToolActivityViewModel);
        Assert.Single(message.TodoActivities);
        Assert.Same(todo, message.TodoActivities[0]);
        Assert.True(message.HasRunActivities);

        message.Activities.Clear();
        Assert.False(message.HasRunActivities);
        Assert.Empty(message.RunActivities);
    }

    [Fact]
    public void ChatMessage_ReasoningBlock_IsRunningUntilCompleted()
    {
        var message = new ChatMessageViewModel(ChatRole.Assistant, string.Empty, "footer");
        var thought = message.AppendReasoning(1, "Inspecting");
        Assert.True(thought.IsTraceRunning);
        Assert.False(thought.IsTraceSuccess);
        Assert.Same(thought, Assert.Single(message.RunActivities));

        message.CompleteThinking(1);
        Assert.False(thought.IsTraceRunning);
        Assert.True(thought.IsTraceSuccess);
    }

    [Fact]
    public void ThinkingTrace_PreviewText_CollapsesWhitespaceAndTruncates()
    {
        var thought = new ThinkingTraceViewModel(1);
        thought.Append("  git log   -S \"dark\"\n\n --oneline\tHEAD  ");
        Assert.Equal("git log -S \"dark\" --oneline HEAD", thought.PreviewText);

        thought.Append(new string('x', 400));
        Assert.Equal(180, thought.PreviewText.Length);
        Assert.EndsWith("…", thought.PreviewText);
        Assert.DoesNotContain('\n', thought.PreviewText);
    }

    [Fact]
    public void ToolActivity_ShellTraceLabel_FollowsStatusAndLanguage()
    {
        try
        {
            UseLanguage("en");
            var command = new ToolActivityViewModel("cmd", "run_command", "{\"command\":\"git show abc\"}", iteration: 1);
            Assert.Equal("Terminal command", command.TraceLabel);
            Assert.False(command.IsTraceRunning);
            Assert.False(command.IsTraceSuccess);
            Assert.False(command.IsTraceFailure);

            command.MarkRunning(1);
            Assert.Equal("Terminal command running", command.TraceLabel);
            Assert.True(command.IsTraceRunning);

            command.Complete(ToolResult.Ok("ok"), TimeSpan.FromMilliseconds(5), 1);
            Assert.Equal("Terminal command ran", command.TraceLabel);
            Assert.True(command.IsTraceSuccess);
            Assert.False(command.IsTraceRunning);

            command.Complete(ToolResult.Fail("exit", "failed"), TimeSpan.FromMilliseconds(5), 2);
            Assert.Equal("Terminal command failed", command.TraceLabel);
            Assert.True(command.IsTraceFailure);

            var rejected = new ToolActivityViewModel("cmd-2", "run_command", "{\"command\":\"rm -rf\"}", iteration: 1);
            rejected.Reject(ToolResult.Fail("rejected", "Not approved."), 1);
            Assert.Equal("Terminal command rejected", rejected.TraceLabel);
            Assert.True(rejected.IsTraceFailure);

            UseLanguage("fr");
            command.RefreshLanguage();
            Assert.Equal("Échec de la commande terminal", command.TraceLabel);

            rejected.RefreshLanguage();
            Assert.Equal("Commande terminal refusée", rejected.TraceLabel);

            UseLanguage("ar");
            command.RefreshLanguage();
            Assert.NotEqual("Échec de la commande terminal", command.TraceLabel);
            Assert.False(string.IsNullOrWhiteSpace(command.TraceLabel));
        }
        finally
        {
            UseLanguage("en");
        }
    }

    [Fact]
    public void ToolActivity_NonShellTraceLabel_UsesActionLabel()
    {
        UseLanguage("en");
        var edit = new ToolActivityViewModel("edit", "edit_file", "{\"path\":\"src/App.cs\"}", iteration: 1);
        Assert.Equal(edit.ActionLabel, edit.TraceLabel);
        Assert.Equal("src/App.cs", edit.TracePreview);
    }

    [Fact]
    public void ToolActivity_TracePreview_CollapsesAndTruncates()
    {
        UseLanguage("en");
        var longCommand = "git show " + string.Join(" ", Enumerable.Repeat("--stat", 80));
        var command = new ToolActivityViewModel("cmd", "run_command", "{\"command\":\"" + longCommand + "\"}", iteration: 1);

        Assert.Equal(180, command.TracePreview.Length);
        Assert.EndsWith("…", command.TracePreview);
        Assert.DoesNotContain('\n', command.TracePreview);

        var multiLine = new ToolActivityViewModel("cmd-2", "run_command", "{\"command\":\"git   show\\n\\n--oneline\"}", iteration: 1);
        Assert.Equal("git show --oneline", multiLine.TracePreview);
    }

    [Fact]
    public void ChatMessage_RefreshToolSummary_RefreshesShellLabels()
    {
        try
        {
            UseLanguage("en");
            var message = new ChatMessageViewModel(ChatRole.Assistant, string.Empty, "footer");
            var command = new ToolActivityViewModel("cmd", "run_command", "{\"command\":\"dotnet build\"}", iteration: 1);
            message.Activities.Add(command);
            command.Complete(ToolResult.Ok("ok"), TimeSpan.FromMilliseconds(5), 1);
            Assert.Equal("Terminal command ran", command.TraceLabel);

            UseLanguage("fr");
            message.RefreshToolSummary();
            Assert.Equal("Commande terminal exécutée", command.TraceLabel);
        }
        finally
        {
            UseLanguage("en");
        }
    }
}
