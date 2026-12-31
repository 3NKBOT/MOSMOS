using MOSMOS.Core.Agents;
using MOSMOS.Core.Services;
using MOSMOS.Models;

namespace MOSMOS.Tests.Core;

public sealed class ContextCompactorTests
{
    [Fact]
    public void SmallConversationIsUnchanged()
    {
        var request = new ChatMessage(ChatRole.User, "Current task");
        var messages = new List<ChatMessage> { new(ChatRole.System, "Rules"), request };
        var result = ContextCompactor.Compact(messages, request, 8192);
        Assert.False(result.Compacted);
        Assert.Equal(result.BeforeTokens, result.AfterTokens);
        Assert.Same(request, messages[^1]);
    }

    [Fact]
    public void CompactsOldExchangesAndKeepsCurrentRequestAndSystem()
    {
        var system = new ChatMessage(ChatRole.System, "Follow the user.");
        var request = new ChatMessage(ChatRole.User, "Implement the requested change.");
        var messages = new List<ChatMessage> { system };
        for (var i = 0; i < 12; i++)
            messages.Add(new ChatMessage(ChatRole.User, $"Earlier {i}: " + new string('x', 500)));
        messages.Add(request);
        var result = ContextCompactor.Compact(messages, request, 1500);
        Assert.True(result.Compacted);
        Assert.True(result.AfterTokens < result.BeforeTokens);
        Assert.True(result.AfterTokens <= 1350);
        Assert.Same(system, messages[0]);
        Assert.Contains(messages, message => ReferenceEquals(message, request));
        Assert.Contains(messages, message => message.Content.Contains("Earlier conversation and tool activity"));
    }

    [Fact]
    public void KeepsToolExchangesTogetherAcrossRepeatedCompaction()
    {
        var request = new ChatMessage(ChatRole.User, "Inspect the project.");
        var messages = new List<ChatMessage> { new(ChatRole.System, "Rules"), request };
        for (var i = 0; i < 14; i++)
        {
            messages.Add(new ChatMessage(ChatRole.Assistant, "")
            {
                ToolCalls = [new ToolCall(i.ToString(), "read_file", "{\"path\":\"File.cs\"}")]
            });
            messages.Add(new ChatMessage(ChatRole.Tool, new string('x', 700))
            {
                ToolCallId = i.ToString(), ToolName = "read_file"
            });
        }
        Assert.True(ContextCompactor.Compact(messages, request, 1800).Compacted);
        for (var i = 20; i < 30; i++)
            messages.Add(new ChatMessage(ChatRole.Assistant, new string('y', 600)));
        Assert.True(ContextCompactor.Compact(messages, request, 1800).Compacted);
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role == ChatRole.Tool)
            {
                Assert.True(i > 0);
                Assert.Contains(messages[i - 1].ToolCalls!, call => call.Id == messages[i].ToolCallId);
            }
            if (messages[i].ToolCalls is { Count: > 0 } calls)
            {
                Assert.True(i + 1 < messages.Count);
                Assert.Equal(calls[0].Id, messages[i + 1].ToolCallId);
            }
        }
        Assert.Contains(messages, message => ReferenceEquals(message, request));
    }

    [Fact]
    public void KeepsNewestToolExchangeWhenFixedOverheadConsumesMostOfTheBudget()
    {
        var (messages, request, tools, system) = CreateAgentConversation(groupCount: 8);
        var newestCall = messages[^2];
        var newestResult = messages[^1];
        var oldestResult = messages[3];

        const int capacity = 8800;
        var result = ContextCompactor.Compact(messages, request, capacity, tools);

        Assert.True(result.Compacted);
        Assert.True(result.BeforeTokens > (int)(capacity * 0.75));
        Assert.True(result.AfterTokens < result.BeforeTokens);
        Assert.True(result.AfterTokens <= (int)(capacity * 0.90));
        Assert.Same(system, messages[0]);
        Assert.Contains(messages, message => ReferenceEquals(message, request));
        Assert.Contains(messages, message => ReferenceEquals(message, newestCall));
        Assert.Contains(messages, message => ReferenceEquals(message, newestResult));
        Assert.DoesNotContain(messages, message => ReferenceEquals(message, oldestResult));
        Assert.Contains(messages, message =>
            message.Role == ChatRole.Assistant &&
            message.Content.StartsWith("Earlier conversation and tool activity", StringComparison.Ordinal));
        AssertToolExchangesAreIntact(messages);
    }

    [Fact]
    public void KeepsNewestToolExchangeWhenTrailingSteeringMessageFollowsIt()
    {
        var (messages, request, tools, _) = CreateAgentConversation(groupCount: 8);
        var newestCall = messages[^2];
        var newestResult = messages[^1];
        var oldestResult = messages[3];
        var steering = new ChatMessage(ChatRole.User,
            "Todo progress: 0/5 steps completed. Work only on step 1 of 5 now: \"Inspect the files\". Do not give the final answer while any step remains unfinished.");
        messages.Add(steering);

        const int capacity = 8800;
        var result = ContextCompactor.Compact(messages, request, capacity, tools);

        Assert.True(result.Compacted);
        Assert.True(result.AfterTokens <= (int)(capacity * 0.90));
        Assert.Contains(messages, message => ReferenceEquals(message, newestCall));
        Assert.Contains(messages, message => ReferenceEquals(message, newestResult));
        Assert.Contains(messages, message => ReferenceEquals(message, steering));
        Assert.DoesNotContain(messages, message => ReferenceEquals(message, oldestResult));
        Assert.True(messages.IndexOf(newestCall) < messages.IndexOf(newestResult));
        Assert.True(messages.IndexOf(newestResult) < messages.IndexOf(steering));
        AssertToolExchangesAreIntact(messages);
    }

    [Fact]
    public void DoesNotDiscardTheOnlyToolExchangeWhenCompactionCannotShrinkIt()
    {
        var (messages, request, tools, _) = CreateAgentConversation(groupCount: 1);
        var original = messages.ToArray();

        var result = ContextCompactor.Compact(messages, request, 8192, tools);

        Assert.True(result.BeforeTokens > (int)(8192 * 0.75));
        Assert.False(result.Compacted);
        Assert.Equal(original.Length, messages.Count);
        for (var i = 0; i < original.Length; i++)
            Assert.Same(original[i], messages[i]);
        Assert.Contains(messages, message => ReferenceEquals(message, request));
    }

    [Fact]
    public void KeepsSyntheticToolImageMessagesGroupedWithTheirToolExchange()
    {
        var request = new ChatMessage(ChatRole.User, "Look at the app.");
        var messages = new List<ChatMessage> { new(ChatRole.System, "Rules"), request };
        for (var i = 0; i < 14; i++)
        {
            var call = $"cap-{i}";
            messages.Add(new ChatMessage(ChatRole.Assistant, "")
            {
                ToolCalls = [new ToolCall(call, "capture_screen", "{}")],
            });
            messages.Add(new ChatMessage(ChatRole.Tool, $"Captured screen {i}: saved as .mosmos/screenshots/{i}.jpg")
            {
                ToolCallId = call,
                ToolName = "capture_screen",
            });
            messages.Add(new ChatMessage(ChatRole.User, "Images returned by tool 'capture_screen':")
            {
                ToolName = "capture_screen",
                Images = [new ImageAttachment("image/jpeg", "AAECAw==", $".mosmos/screenshots/{i}.jpg")],
            });
        }

        var result = ContextCompactor.Compact(messages, request, 16000);

        Assert.True(result.Compacted);
        Assert.True(result.AfterTokens <= (int)(16000 * 0.90));
        Assert.Contains(messages, message => ReferenceEquals(message, request));
        Assert.Contains(messages, message => message.Role == ChatRole.User && message.ToolName == "capture_screen");
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role == ChatRole.Tool)
            {
                Assert.True(i > 0);
                Assert.Contains(messages[i - 1].ToolCalls!, call => call.Id == messages[i].ToolCallId);
            }

            if (messages[i].ToolCalls is { Count: > 0 } calls)
            {
                Assert.True(i + 1 < messages.Count);
                Assert.Equal(calls[0].Id, messages[i + 1].ToolCallId);
            }

            if (messages[i].Role == ChatRole.User
                && messages[i].ToolName == "capture_screen"
                && messages[i].Images is { Count: > 0 })
            {
                Assert.True(i >= 2);
                Assert.Equal(ChatRole.Tool, messages[i - 1].Role);
                Assert.Equal(messages[i - 1].ToolCallId, messages[i - 2].ToolCalls![0].Id);
            }
        }
    }

    [Fact]
    public void RejectsAnOversizedCurrentRequestWithoutChangingIt()
    {
        var request = new ChatMessage(ChatRole.User, new string('x', 6000));
        var messages = new List<ChatMessage> { request };
        Assert.Throws<InvalidOperationException>(() => ContextCompactor.Compact(messages, request, 1000));
        Assert.Same(request, Assert.Single(messages));
    }

    [Fact]
    public void IncludesToolDefinitionsInBudget()
    {
        var request = new ChatMessage(ChatRole.User, "Task");
        var tools = new[] { new ToolDefinition { Name = "tool", Description = new string('x', 4000), ParametersSchemaJson = "{}" } };
        Assert.Throws<InvalidOperationException>(() =>
            ContextCompactor.Compact([request], request, 1000, tools));
    }

    [Fact]
    public void EstimateTokens_CountsEachAttachedImageAtTheConfiguredRate()
    {
        var plain = new ChatMessage(ChatRole.User, "Describe the screenshots.");
        var images = Enumerable.Range(0, 2)
            .Select(index => new ImageAttachment("image/png", "iVBORw0KGgo=", $"shot-{index}.png"))
            .ToArray();
        var withImages = plain with { Images = images };

        Assert.Equal(
            ContextCompactor.EstimateTokens([plain]) + (2 * ContextCompactor.EstimatedTokensPerImage),
            ContextCompactor.EstimateTokens([withImages]));
    }

    [Fact]
    public void Compaction_RejectsCurrentRequestWithImagesThatExceedTheBudget()
    {
        var request = new ChatMessage(ChatRole.User, "Look at these.")
        {
            Images = Enumerable.Range(0, 4)
                .Select(index => new ImageAttachment("image/png", "iVBORw0KGgo=", $"shot-{index}.png"))
                .ToArray(),
        };

        Assert.Throws<InvalidOperationException>(() => ContextCompactor.Compact([request], request, 1000));
    }

    [Fact]
    public void RequiresTheCurrentRequestInTheConversation()
    {
        var request = new ChatMessage(ChatRole.User, "Task");
        Assert.Throws<ArgumentException>(() => ContextCompactor.Compact([], request, null));
    }

    private static (List<ChatMessage> Messages, ChatMessage Request, IReadOnlyList<ToolDefinition> Tools, ChatMessage System)
        CreateAgentConversation(int groupCount)
    {
        var task = new AgentTask
        {
            TaskId = "task-1",
            UserRequest = "Explore the project structure.",
            ProviderId = "ollama-local",
            ModelId = "test-model",
        };
        var system = new ChatMessage(ChatRole.System, new DefaultAgentPlanner().BuildSystemPrompt(
            task, new AgentExecutionContext { TaskId = task.TaskId, WorkspaceRoot = @"C:\workspace" }));
        var request = new ChatMessage(ChatRole.User, task.UserRequest);
        var messages = new List<ChatMessage> { system, request };
        for (var i = 0; i < groupCount; i++)
        {
            var id = $"call-{i}";
            messages.Add(new ChatMessage(ChatRole.Assistant, string.Empty)
            {
                ToolCalls = [new ToolCall(id, "get_project_structure", "{\"path\":\".\"}")],
            });
            messages.Add(new ChatMessage(ChatRole.Tool, $"Result {i}:\n" + new string((char)('a' + i % 26), 2400))
            {
                ToolCallId = id,
                ToolName = "get_project_structure",
            });
        }

        var tools = Enumerable.Range(0, 22)
            .Select(i => new ToolDefinition
            {
                Name = $"tool_{i:00}",
                Description = $"Tool number {i} " + new string('d', 130),
                ParametersSchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"options\":{\"type\":\"string\",\"description\":\"" + new string('x', 320) + "\"}}}",
            })
            .ToArray();
        return (messages, request, tools, system);
    }

    private static void AssertToolExchangesAreIntact(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role == ChatRole.Tool)
            {
                Assert.True(i > 0);
                Assert.Contains(messages[i - 1].ToolCalls!, call => call.Id == messages[i].ToolCallId);
            }
            if (messages[i].ToolCalls is { Count: > 0 } calls)
            {
                Assert.True(i + 1 < messages.Count);
                Assert.Equal(calls[0].Id, messages[i + 1].ToolCallId);
            }
        }
    }
}
