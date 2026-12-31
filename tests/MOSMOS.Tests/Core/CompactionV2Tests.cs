using MOSMOS.Core.Services;
using MOSMOS.Models;

namespace MOSMOS.Tests.Core;

public sealed class CompactionV2Tests
{
    [Fact]
    public async Task Compact_MicrocompactsOldToolResultsAndKeepsNewestThreeExchanges()
    {
        var (messages, request) = CreateToolConversation(exchangeCount: 10, resultLength: 3000);

        var result = await ContextCompactor.CompactAsync(
            messages,
            request,
            windowTokens: 8192,
            tools: null,
            new CompactionOptions
            {
                KeepRecentToolExchanges = 3,
                ModelSummary = false,
            });

        Assert.True(result.Compacted);
        Assert.False(result.UsedModelSummary);
        Assert.Equal(0, result.RemovedMessages);
        Assert.Equal(7, result.MicrocompactedMessages);
        Assert.True(result.AfterTokens < result.BeforeTokens);

        var toolResults = messages.Where(message => message.Role == ChatRole.Tool).ToList();
        Assert.Equal(10, toolResults.Count);
        Assert.All(toolResults.Take(7), message =>
            Assert.StartsWith("[Old tool result omitted to save context:", message.Content, StringComparison.Ordinal));
        Assert.All(toolResults.Skip(7), message =>
        {
            Assert.DoesNotContain("Old tool result omitted", message.Content, StringComparison.Ordinal);
            Assert.True(message.Content!.Length > 3000);
        });
    }

    [Fact]
    public async Task Compact_MicrocompactionCountsToolExchangesWhenSteeringFollowsThem()
    {
        var (messages, request) = CreateToolConversation(exchangeCount: 10, resultLength: 3000);
        messages.Add(new ChatMessage(ChatRole.User, "Todo progress: 9/10 steps completed. Work on the current step."));

        var result = await ContextCompactor.CompactAsync(
            messages,
            request,
            windowTokens: 8192,
            tools: null,
            new CompactionOptions
            {
                KeepRecentToolExchanges = 3,
                ModelSummary = false,
            });

        Assert.True(result.Compacted);
        Assert.Equal(7, result.MicrocompactedMessages);
        var toolResults = messages.Where(message => message.Role == ChatRole.Tool).ToList();
        Assert.Equal(10, toolResults.Count);
        Assert.All(toolResults.Take(7), message =>
            Assert.StartsWith("[Old tool result omitted to save context:", message.Content, StringComparison.Ordinal));
        Assert.All(toolResults.Skip(7), message =>
            Assert.DoesNotContain("Old tool result omitted", message.Content, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Compact_MicrocompactionDisabledWritesStructuredExtractiveSummary()
    {
        var (messages, request) = CreateRichConversation();

        var result = await ContextCompactor.CompactAsync(
            messages,
            request,
            windowTokens: 1500,
            tools: null,
            new CompactionOptions
            {
                MicrocompactEnabled = false,
                ModelSummary = false,
            });

        Assert.True(result.Compacted);
        Assert.False(result.UsedModelSummary);
        Assert.True(result.RemovedMessages > 0);
        Assert.Contains(messages, message => ReferenceEquals(message, request));
        Assert.Equal(ChatRole.System, messages[0].Role);

        var summary = Assert.Single(messages, message =>
            message.Role == ChatRole.User && message.Content.StartsWith(ContextCompactor.SummaryPrefix, StringComparison.Ordinal));
        var text = summary.Content!;
        Assert.Contains("User requests and intent:", text, StringComparison.Ordinal);
        Assert.Contains("Files touched or inspected:", text, StringComparison.Ordinal);
        Assert.Contains("- Program.cs (read_file)", text, StringComparison.Ordinal);
        Assert.Contains("Errors and fixes:", text, StringComparison.Ordinal);
        Assert.Contains("Actions, tool results and findings:", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compact_ModelSummaryIsUsedWithFocusAndContinuationWrapper()
    {
        var (messages, request) = CreateRichConversation();
        string? capturedPrompt = null;

        var result = await ContextCompactor.CompactAsync(
            messages,
            request,
            windowTokens: 1500,
            tools: null,
            new CompactionOptions
            {
                MicrocompactEnabled = false,
                ModelSummary = true,
                Focus = "focus on Program.cs",
            },
            summarizer: (prompt, _) =>
            {
                capturedPrompt = prompt;
                return Task.FromResult<string?>("1) Intent: fix the Program.cs build error.\n2) Next step: run tests.");
            });

        Assert.True(result.Compacted);
        Assert.True(result.UsedModelSummary);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("Focus the summary on: focus on Program.cs", capturedPrompt!, StringComparison.Ordinal);
        Assert.Contains("Conversation transcript to summarize:", capturedPrompt!, StringComparison.Ordinal);

        var summary = Assert.Single(messages, message =>
            message.Role == ChatRole.User && message.Content.StartsWith(ContextCompactor.ContinuationPrefix, StringComparison.Ordinal));
        Assert.Contains("Compaction focus: focus on Program.cs", summary.Content!, StringComparison.Ordinal);
        Assert.Contains("2) Next step: run tests.", summary.Content!, StringComparison.Ordinal);
        Assert.DoesNotContain(ContextCompactor.SummaryPrefix, summary.Content!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compact_ModelSummaryFailureFallsBackToExtractiveSummary()
    {
        var (messages, request) = CreateRichConversation();

        var result = await ContextCompactor.CompactAsync(
            messages,
            request,
            windowTokens: 1500,
            tools: null,
            new CompactionOptions { MicrocompactEnabled = false, ModelSummary = true },
            summarizer: (_, _) => throw new InvalidOperationException("summarizer unavailable"));

        Assert.True(result.Compacted);
        Assert.False(result.UsedModelSummary);
        Assert.Single(messages, message =>
            message.Role == ChatRole.User && message.Content.StartsWith(ContextCompactor.SummaryPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Compact_PinnedMessagesSurviveCompaction()
    {
        var (messages, request, pinned) = CreateConversationWithPinnedNote();

        var result = await ContextCompactor.CompactAsync(
            messages,
            request,
            windowTokens: 1500,
            tools: null,
            new CompactionOptions
            {
                MicrocompactEnabled = false,
                ModelSummary = false,
                PinnedMessages = [pinned],
            });

        Assert.True(result.Compacted);
        Assert.Contains(messages, message => ReferenceEquals(message, pinned));
        Assert.Equal("Pinned note: keep this instruction visible.", pinned.Content);
        Assert.Contains(messages, message => ReferenceEquals(message, request));
    }

    [Fact]
    public async Task Compact_AppendsRehydrationAndPreCompactHookNotesToSummary()
    {
        var (messages, request) = CreateRichConversation();

        var result = await ContextCompactor.CompactAsync(
            messages,
            request,
            windowTokens: 1500,
            tools: null,
            new CompactionOptions
            {
                MicrocompactEnabled = false,
                ModelSummary = false,
                HookNote = "Remember the failing test name before continuing.",
                RehydrationText = "Recent files:\nProgram.cs\nTests/ProgramTests.cs",
            });

        Assert.True(result.Compacted);
        var summary = Assert.Single(messages, message =>
            message.Role == ChatRole.User && message.Content.StartsWith(ContextCompactor.SummaryPrefix, StringComparison.Ordinal));
        Assert.Contains("PreCompact hook notes:\nRemember the failing test name before continuing.", summary.Content!, StringComparison.Ordinal);
        Assert.Contains("Rehydration for continuing the task (current workspace state):\nRecent files:\nProgram.cs\nTests/ProgramTests.cs", summary.Content!, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRehydration_IncludesRecentFilesProjectContextInstructionsAndSkills()
    {
        var text = ContextCompactor.BuildRehydration(
            ["Program.cs", "  ", "Tests/ProgramTests.cs"],
            "Repository rules: run tests with dotnet test -m:1.",
            "Plan step 1: fix Program.cs",
            ["code-review", "testing"]);

        Assert.Contains("Recent files:\nProgram.cs\nTests/ProgramTests.cs", text, StringComparison.Ordinal);
        Assert.Contains("Task plan and project reference:\nPlan step 1: fix Program.cs", text, StringComparison.Ordinal);
        Assert.Contains("Repository instructions (excerpt):\nRepository rules: run tests with dotnet test -m:1.", text, StringComparison.Ordinal);
        Assert.Contains("Active skills: code-review, testing", text, StringComparison.Ordinal);
        Assert.Empty(ContextCompactor.BuildRehydration(null, null, null, null));
    }

    [Fact]
    public async Task CompactHistory_MakesModelSummaryAndKeepsNewestMessages()
    {
        var history = CreateHistory(6);
        string? capturedPrompt = null;

        var result = await ContextCompactor.CompactHistoryAsync(
            history,
            windowTokens: 8192,
            tools: null,
            new CompactionOptions { KeepTailMessages = 2, ModelSummary = true, Focus = "tests" },
            summarizer: (prompt, _) =>
            {
                capturedPrompt = prompt;
                return Task.FromResult<string?>("1) Intent: add tests.\n2) Next step: run dotnet test.");
            });

        Assert.True(result.Compacted);
        Assert.True(result.UsedModelSummary);
        Assert.Equal(4, result.RemovedMessages);
        Assert.Equal(3, result.Messages.Count);
        Assert.Equal(ChatRole.User, result.Messages[0].Role);
        Assert.StartsWith(ContextCompactor.HistoryModelSummaryPrefix, result.Messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("Compaction focus: tests", result.Messages[0].Content!, StringComparison.Ordinal);
        Assert.Contains("2) Next step: run dotnet test.", result.Messages[0].Content!, StringComparison.Ordinal);
        Assert.Same(history[4], result.Messages[1]);
        Assert.Same(history[5], result.Messages[2]);
        Assert.Same(result.Messages[0], result.SummaryMessage);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("Focus the summary on: tests", capturedPrompt!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompactHistory_FallsBackToExtractiveSummaryAndRejectsTinyHistory()
    {
        var history = CreateHistory(6);

        var result = await ContextCompactor.CompactHistoryAsync(
            history,
            windowTokens: 8192,
            tools: null,
            new CompactionOptions { KeepTailMessages = 2, ModelSummary = true },
            summarizer: (_, _) => throw new InvalidOperationException("no utility model"));

        Assert.True(result.Compacted);
        Assert.False(result.UsedModelSummary);
        Assert.StartsWith(ContextCompactor.HistorySummaryPrefix, result.Messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("User requests and intent:", result.Messages[0].Content!, StringComparison.Ordinal);

        var tiny = CreateHistory(2);
        var unchanged = await ContextCompactor.CompactHistoryAsync(
            tiny,
            windowTokens: 8192,
            tools: null,
            new CompactionOptions { KeepTailMessages = 2 });

        Assert.False(unchanged.Compacted);
        Assert.Null(unchanged.SummaryMessage);
        Assert.Equal(0, unchanged.RemovedMessages);
        Assert.Same(tiny[0], unchanged.Messages[0]);
        Assert.Same(tiny[1], unchanged.Messages[1]);
    }

    [Fact]
    public void NeedsCompaction_RespectsCustomTriggerFraction()
    {
        var message = new ChatMessage(ChatRole.User, new string('x', 2400));
        var messages = new List<ChatMessage> { message };
        Assert.True(ContextCompactor.EstimateTokens(messages) is > 750 and < 900);

        Assert.True(ContextCompactor.NeedsCompaction(messages, windowTokens: 1000));
        Assert.False(ContextCompactor.NeedsCompaction(
            messages,
            windowTokens: 1000,
            tools: null,
            options: new CompactionOptions { TriggerFraction = 0.9 }));
    }

    private static (List<ChatMessage> Messages, ChatMessage Request) CreateToolConversation(int exchangeCount, int resultLength)
    {
        var messages = new List<ChatMessage> { new(ChatRole.System, "Rules") };
        var request = new ChatMessage(ChatRole.User, "Check the build output.");
        messages.Add(request);
        for (var i = 0; i < exchangeCount; i++)
        {
            var id = $"call-{i}";
            messages.Add(new ChatMessage(ChatRole.Assistant, string.Empty)
            {
                ToolCalls = [new ToolCall(id, "read_file", $"{{\"path\":\"File{i}.cs\"}}")],
            });
            messages.Add(new ChatMessage(ChatRole.Tool, $"Result for {i:D2}:\n" + new string((char)('a' + i % 26), resultLength))
            {
                ToolCallId = id,
                ToolName = "read_file",
            });
        }

        return (messages, request);
    }

    private static (List<ChatMessage> Messages, ChatMessage Request) CreateRichConversation()
    {
        var messages = new List<ChatMessage> { new(ChatRole.System, "Rules") };
        messages.Add(new ChatMessage(ChatRole.User, "Earlier: fix the Program.cs build error. " + new string('a', 500)));
        messages.Add(new ChatMessage(ChatRole.Assistant, string.Empty)
        {
            ToolCalls = [new ToolCall("c1", "read_file", """{"path":"Program.cs"}""")],
        });
        messages.Add(new ChatMessage(ChatRole.Tool, "Error: Program.cs(3,1) failed to compile. " + new string('b', 500))
        {
            ToolCallId = "c1",
            ToolName = "read_file",
        });
        messages.Add(new ChatMessage(ChatRole.Assistant, "Fixed Program.cs by correcting the syntax. " + new string('c', 500)));
        messages.Add(new ChatMessage(ChatRole.User, "Now add tests for Program.cs. " + new string('d', 500)));
        messages.Add(new ChatMessage(ChatRole.Assistant, string.Empty)
        {
            ToolCalls = [new ToolCall("c2", "read_file", """{"path":"Tests/ProgramTests.cs"}""")],
        });
        messages.Add(new ChatMessage(ChatRole.Tool, "namespace Tests { class ProgramTests {} } " + new string('e', 500))
        {
            ToolCallId = "c2",
            ToolName = "read_file",
        });
        messages.Add(new ChatMessage(ChatRole.User, "Continue please. " + new string('f', 500)));
        var request = new ChatMessage(ChatRole.User, "Continue");
        messages.Add(request);
        return (messages, request);
    }

    private static (List<ChatMessage> Messages, ChatMessage Request, ChatMessage Pinned) CreateConversationWithPinnedNote()
    {
        var pinned = new ChatMessage(ChatRole.User, "Pinned note: keep this instruction visible.");
        var messages = new List<ChatMessage> { new(ChatRole.System, "Rules"), pinned };
        for (var i = 0; i < 12; i++)
        {
            messages.Add(new ChatMessage(ChatRole.User, $"Earlier {i}: " + new string('x', 500)));
        }

        var request = new ChatMessage(ChatRole.User, "Current task");
        messages.Add(request);
        return (messages, request, pinned);
    }

    private static List<ChatMessage> CreateHistory(int count)
    {
        var history = new List<ChatMessage>();
        for (var i = 0; i < count; i++)
        {
            history.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message {i}: " + new string('h', 400)));
        }

        return history;
    }
}
