using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tests.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Core;

public sealed class ToolImageFlowTests
{
    [Fact]
    public async Task ToolImage_IsDeliveredAsSyntheticUserMessageAfterTheToolResult()
    {
        using var workspace = new TempDirectory();
        var tool = new ScriptedImageTool(imageCount: 1);
        var chat = new ScriptedChatService { SupportsImagesHandler = (_, _) => true };
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("cap-1", "capture_screen", "{}")));
        chat.Enqueue(AgentScripts.Reply("The desktop shows a terminal."));

        var result = await CreateAgent(chat, tool).RunAsync(CreateTask(), CreateContext(workspace.Path));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("The desktop shows a terminal.", result.FinalResponse);
        Assert.Equal(2, chat.Requests.Count);
        Assert.DoesNotContain(chat.Requests[0].Messages, message => message.Images is { Count: > 0 });

        var messages = chat.Requests[1].Messages.ToList();
        var toolIndex = messages.FindIndex(message => message.Role == ChatRole.Tool && message.ToolCallId == "cap-1");
        Assert.True(toolIndex >= 0);
        Assert.Contains(".mosmos/screenshots/cap-1.jpg", messages[toolIndex].Content, StringComparison.Ordinal);
        Assert.Null(messages[toolIndex].Images);

        var imageMessage = messages[toolIndex + 1];
        Assert.Equal(ChatRole.User, imageMessage.Role);
        Assert.Equal("capture_screen", imageMessage.ToolName);
        Assert.Equal("Images returned by tool 'capture_screen':", imageMessage.Content);
        var attachment = Assert.Single(imageMessage.Images!);
        Assert.Equal("image/jpeg", attachment.MediaType);
        Assert.Equal("AAECAw==", attachment.Base64Data);
        Assert.Equal(".mosmos/screenshots/cap-1-0.jpg", attachment.Name);
        Assert.Single(messages, message => message.Images is { Count: > 0 });
    }

    [Fact]
    public async Task ToolImage_IsStrippedWithNote_WhenModelDoesNotSupportImages()
    {
        using var workspace = new TempDirectory();
        var tool = new ScriptedImageTool(imageCount: 1);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("cap-1", "capture_screen", "{}")));
        chat.Enqueue(AgentScripts.Reply("The model cannot view the image."));

        var result = await CreateAgent(chat, tool).RunAsync(CreateTask(), CreateContext(workspace.Path));

        Assert.True(result.Succeeded, result.Error);
        var messages = chat.Requests[1].Messages;
        Assert.DoesNotContain(messages, message => message.Images is { Count: > 0 });
        var toolMessage = Assert.Single(messages, message => message.Role == ChatRole.Tool);
        Assert.Contains(".mosmos/screenshots/cap-1.jpg", toolMessage.Content, StringComparison.Ordinal);
        var imageMessage = Assert.Single(messages, message => message.Role == ChatRole.User && message.ToolName == "capture_screen");
        Assert.Null(imageMessage.Images);
        Assert.Contains("does not accept image input", imageMessage.Content, StringComparison.Ordinal);
        Assert.Contains("get_ui_tree", imageMessage.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolImages_BeyondPerRequestBudget_DropOldestWithNote()
    {
        using var workspace = new TempDirectory();
        var tool = new ScriptedImageTool(imageCount: 4);
        var chat = new ScriptedChatService { SupportsImagesHandler = (_, _) => true };
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("cap-1", "capture_screen", "{}")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("cap-2", "capture_screen", "{}")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("cap-3", "capture_screen", "{}")));
        chat.Enqueue(AgentScripts.Reply("All three screenshots were captured."));

        var result = await CreateAgent(chat, tool).RunAsync(CreateTask(), CreateContext(workspace.Path));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(4, chat.Requests.Count);

        var thirdRequestImages = chat.Requests[2].Messages
            .Where(message => message.Role == ChatRole.User && message.ToolName == "capture_screen")
            .ToArray();
        Assert.Equal(2, thirdRequestImages.Length);
        Assert.All(thirdRequestImages, message =>
        {
            Assert.Equal(4, message.Images!.Count);
            Assert.DoesNotContain("omitted", message.Content, StringComparison.Ordinal);
        });

        var finalRequest = chat.Requests[3].Messages;
        var imageMessages = finalRequest
            .Where(message => message.Role == ChatRole.User && message.ToolName == "capture_screen")
            .ToArray();
        Assert.Equal(3, imageMessages.Length);
        Assert.Null(imageMessages[0].Images);
        Assert.Contains("omitted to stay within the per-request image limit", imageMessages[0].Content, StringComparison.Ordinal);
        Assert.Equal(4, imageMessages[1].Images!.Count);
        Assert.Equal(4, imageMessages[2].Images!.Count);
        Assert.Equal(ImageAttachmentRules.MaximumImagesPerRequest, finalRequest.Sum(message => message.Images?.Count ?? 0));
        Assert.Equal(3, finalRequest.Count(message => message.Role == ChatRole.Tool && message.ToolName == "capture_screen"));
    }

    [Fact]
    public void PlanModeFilter_KeepsDesktopObservationToolsAndDropsDesktopInputTools()
    {
        var tools = new[] { "capture_screen", "list_windows", "get_ui_tree", "activate_window", "mouse_click", "type_text", "key_press", "read_file" }
            .Select(name => new ToolDefinition { Name = name, Description = name, ParametersSchemaJson = "{}" })
            .ToArray();

        var filtered = AgentToolPolicy.FilterForPlanMode(tools);

        Assert.Equal(
            ["capture_screen", "list_windows", "get_ui_tree", "read_file"],
            filtered.Select(tool => tool.Name).ToArray());
    }

    [Fact]
    public void PlannerPrompt_DescribesDesktopObservationAndApprovalGatedInput()
    {
        var task = new AgentTask { TaskId = "t", UserRequest = "Click Save in the running app.", ProviderId = "p", ModelId = "m" };

        var prompt = new DefaultAgentPlanner().BuildSystemPrompt(task, new AgentExecutionContext
        {
            TaskId = "t",
            WorkspaceRoot = Path.GetTempPath(),
        });

        Assert.Contains("list_windows", prompt, StringComparison.Ordinal);
        Assert.Contains("get_ui_tree", prompt, StringComparison.Ordinal);
        Assert.Contains("capture_screen", prompt, StringComparison.Ordinal);
        Assert.Contains("require explicit user approval for every call", prompt, StringComparison.Ordinal);
    }

    private static IAgent CreateAgent(ScriptedChatService chat, ITool imageTool)
    {
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(imageTool),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance);
        return new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
    }

    private static AgentTask CreateTask() => new()
    {
        TaskId = "task-images",
        UserRequest = "Take a screenshot and tell me what is on screen.",
        ProviderId = "ollama-local",
        ModelId = "vision-model",
    };

    private static AgentExecutionContext CreateContext(string workspaceRoot) => new()
    {
        TaskId = "task-images",
        WorkspaceRoot = workspaceRoot,
        // Image budgeting is the subject here; keep compaction out of the way.
        ContextWindowTokens = 32768,
    };

    private sealed class ScriptedImageTool(int imageCount) : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "capture_screen",
            Description = "Test double that returns scripted screenshot images.",
            ParametersSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
        {
            var images = Enumerable.Range(0, imageCount)
                .Select(index => new ImageAttachment("image/jpeg", "AAECAw==", $".mosmos/screenshots/{invocation.Call.Id}-{index}.jpg"))
                .ToArray();
            return Task.FromResult(ToolResult.Ok(
                $"Captured {invocation.Call.Id}. Saved as .mosmos/screenshots/{invocation.Call.Id}.jpg.",
                $"Captured {invocation.Call.Id}",
                images));
        }
    }
}
