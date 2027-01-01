using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Tests.Core;

public sealed class GeneralChatTests
{
    [Fact]
    public void AgentToolPolicy_FilterForGeneralChat_KeepsFileWebDesktopCommandAndPlanTools()
    {
        var names = new[]
        {
            "read_file", "list_files", "search_files", "create_file", "edit_file", "delete_file",
            "build_project", "run_tests", "search_web", "read_webpage", "update_task_plan",
            "remember_project_fact", "find_definition", "get_repo_map", "delegate_subagents",
            "capture_screen", "list_windows", "get_ui_tree", "activate_window", "mouse_click",
            "type_text", "key_press", "run_command", "ask_user", "web_fetch",
        };
        var tools = names
            .Select(name => new ToolDefinition { Name = name, Description = name, ParametersSchemaJson = "{}" })
            .ToArray();

        var filtered = AgentToolPolicy.FilterForGeneralChat(tools);

        Assert.Equal(
            [
                "read_file", "list_files", "search_files", "create_file", "edit_file", "delete_file",
                "search_web", "read_webpage", "update_task_plan", "capture_screen", "list_windows",
                "get_ui_tree", "activate_window", "mouse_click", "type_text", "key_press", "run_command",
                "ask_user",
            ],
            filtered.Select(tool => tool.Name).ToArray());
        Assert.True(AgentToolPolicy.IsGeneralChatTool("  TYPE_TEXT "));
        Assert.True(AgentToolPolicy.IsGeneralChatTool("run_command"));
        Assert.True(AgentToolPolicy.IsGeneralChatTool("read_file"));
        Assert.True(AgentToolPolicy.IsGeneralChatTool("create_file"));
        Assert.True(AgentToolPolicy.IsGeneralChatTool("edit_file"));
        Assert.True(AgentToolPolicy.IsGeneralChatTool("delete_file"));
        Assert.False(AgentToolPolicy.IsGeneralChatTool("build_project"));
        Assert.False(AgentToolPolicy.IsGeneralChatTool("run_tests"));
        Assert.False(AgentToolPolicy.IsGeneralChatTool("remember_project_fact"));
        Assert.False(AgentToolPolicy.IsGeneralChatTool("find_definition"));
        Assert.False(AgentToolPolicy.IsGeneralChatTool(""));
        Assert.False(AgentToolPolicy.IsGeneralChatTool(null));
    }

    [Fact]
    public void AgentToolPolicy_GeneralChatPlanMode_KeepsOnlyReadOnlyGeneralTools()
    {
        var names = new[]
        {
            "search_web", "read_webpage", "update_task_plan", "capture_screen", "list_windows",
            "get_ui_tree", "activate_window", "mouse_click", "type_text", "key_press", "run_command",
            "job_start", "read_file", "create_file",
        };
        var tools = names
            .Select(name => new ToolDefinition { Name = name, Description = name, ParametersSchemaJson = "{}" })
            .ToArray();

        var filtered = AgentToolPolicy.FilterForPlanMode(AgentToolPolicy.FilterForGeneralChat(tools));

        Assert.Equal(
            ["search_web", "read_webpage", "update_task_plan", "capture_screen", "list_windows", "get_ui_tree", "read_file"],
            filtered.Select(tool => tool.Name).ToArray());
    }

    [Fact]
    public async Task RunAsync_GeneralChatPlanMode_RejectsDesktopInputAndOffersReadOnlyTools()
    {
        var inputTool = new FakeInputTool();
        var observationTool = new FakeObservationTool();
        using var host = new EditingTestHost(services =>
        {
            services.AddSingleton<ITool>(inputTool);
            services.AddSingleton<ITool>(observationTool);
        });
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "type_text", """{"text":"Hello"}""")));
        chat.Enqueue(AgentScripts.Reply("The type_text call failed because plan mode is read-only, as expected. Plan: observe the app first, then type Hello in Build mode."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-general-plan",
            WorkspaceRoot = host.WorkspaceRoot,
            GeneralChat = true,
            AllowOutsideWorkspace = true,
            PlanOnly = true,
            PermissionPolicy = new ToolPermissionPolicy
            {
                ReadOnly = true,
                ProtectedPaths = AppSettingsDefaults.CreateDefaultProtectedPaths(),
            },
        };

        var result = await agent.RunAsync(new AgentTask
        {
            TaskId = "task-general-plan",
            UserRequest = "Plan how to type Hello.",
            ProviderId = "p",
            ModelId = "m",
        }, context);

        Assert.True(result.Succeeded, result.Error);
        var rejected = Assert.Single(context.ToolInvocations);
        Assert.Equal("type_text", rejected.ToolName);
        Assert.Equal("plan_mode_restricted", rejected.Result.ErrorCode);
        Assert.Equal(0, inputTool.Executions);
        var announcedTools = Assert.IsAssignableFrom<IReadOnlyList<ToolDefinition>>(chat.Requests[0].Tools);
        Assert.All(announcedTools, tool =>
        {
            Assert.True(AgentToolPolicy.IsGeneralChatTool(tool.Name), tool.Name);
            Assert.True(AgentToolPolicy.IsPlanSafe(tool.Name), tool.Name);
        });
        Assert.Contains(announcedTools, tool => tool.Name == "list_windows");
        Assert.DoesNotContain(announcedTools, tool => tool.Name == "type_text" || tool.Name == "run_command");
        Assert.Contains("PLAN MODE IS ACTIVE", chat.Requests[0].Messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("No project workspace is connected", chat.Requests[0].Messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultAgentPlanner_GeneralChatPrompt_DescribesToolsWithoutProjectRules()
    {
        var planner = new DefaultAgentPlanner();
        var task = new AgentTask { TaskId = "t", UserRequest = "Open Notepad and take a screenshot.", ProviderId = "p", ModelId = "m" };
        var scratch = Path.Combine(Path.GetTempPath(), "mosmos-general-scratch");
        var generalPrompt = planner.BuildSystemPrompt(task, new AgentExecutionContext
        {
            TaskId = "t",
            WorkspaceRoot = scratch,
            GeneralChat = true,
        });
        var normalPrompt = planner.BuildSystemPrompt(task, new AgentExecutionContext
        {
            TaskId = "t",
            WorkspaceRoot = scratch,
        });

        Assert.Contains("No project workspace is connected", generalPrompt, StringComparison.Ordinal);
        Assert.Contains($"Internal scratch directory (not a user project): {scratch}", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("Full file access is enabled in this conversation", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("file tools accept absolute paths anywhere on this computer", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("Build, test, memory, and code-navigation tools remain unavailable in general chat", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("When desktop tools are available", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("When web tools are available", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("official documentation, tool and library install instructions", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("winget install --id", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("curl.exe -L -o", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("When update_task_plan is available", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("run_command starts one executable directly without a shell", generalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorized workspace root", generalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("autonomous coding agent", generalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("remember_project_fact", generalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("For C# navigation", generalPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("No project workspace is connected", normalPrompt, StringComparison.Ordinal);
        Assert.Contains("Authorized workspace root", normalPrompt, StringComparison.Ordinal);
        Assert.Contains("autonomous coding agent", normalPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void MOSMOSPaths_GeneralWorkspaceDirectory_IsUnderRoot()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);

        Assert.Equal(Path.Combine(temp.Path, "general-workspace"), paths.GeneralWorkspaceDirectory);
        Assert.StartsWith(paths.RootDirectory, paths.GeneralWorkspaceDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public void MOSMOSPaths_GeneralChatWorkspace_IsIsolatedPerConversation()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);

        var first = paths.GetGeneralChatWorkspace("conversation-a");
        var second = paths.GetGeneralChatWorkspace("conversation-b");
        var sanitized = paths.GetGeneralChatWorkspace("..\\conversation/a");

        Assert.NotEqual(first, second);
        Assert.StartsWith(Path.Combine(paths.GeneralWorkspaceDirectory, "chats"), first, StringComparison.Ordinal);
        Assert.StartsWith(Path.Combine(paths.GeneralWorkspaceDirectory, "chats"), second, StringComparison.Ordinal);
        Assert.Equal(Path.Combine(paths.GeneralWorkspaceDirectory, "chats", "conversationa"), sanitized);
        Assert.False(Directory.Exists(first));
    }

    [Fact]
    public async Task RunAsync_GeneralChat_OffersFileToolsAndReadsFiles()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("README.md"), "Project notes.");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "read_file", """{"path":"README.md"}""")));
        chat.Enqueue(AgentScripts.Reply("README.md says: Project notes."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-general",
            WorkspaceRoot = host.WorkspaceRoot,
            GeneralChat = true,
            AllowOutsideWorkspace = true,
        };

        var result = await agent.RunAsync(new AgentTask
        {
            TaskId = "task-general",
            UserRequest = "Read README.md.",
            ProviderId = "p",
            ModelId = "m",
        }, context);

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(host.Changes.GetChanges(host.WorkspaceRoot));
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.Equal("read_file", invocation.ToolName);
        Assert.True(invocation.Result.Success, invocation.Result.ErrorMessage);
        Assert.Contains("Project notes.", invocation.Result.Content, StringComparison.Ordinal);
        var announcedTools = Assert.IsAssignableFrom<IReadOnlyList<ToolDefinition>>(chat.Requests[0].Tools);
        Assert.All(announcedTools, tool => Assert.True(AgentToolPolicy.IsGeneralChatTool(tool.Name), tool.Name));
        Assert.Contains(announcedTools, tool => tool.Name == "read_file");
        Assert.Contains(announcedTools, tool => tool.Name == "create_file");
        Assert.Contains(announcedTools, tool => tool.Name == "edit_file");
        Assert.DoesNotContain(announcedTools, tool => tool.Name == "build_project" || tool.Name == "run_tests");
        Assert.Contains("Full file access is enabled in this conversation", chat.Requests[0].Messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("No project workspace is connected", chat.Requests[0].Messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_GeneralChat_FullAccessEditsExternalFileAndRollsBack()
    {
        using var host = new EditingTestHost();
        var scratch = Path.Combine(host.AppDataRoot, "general-workspace");
        Directory.CreateDirectory(scratch);
        var external = host.WorkspacePath("notes.txt");
        await File.WriteAllTextAsync(external, "before\n");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "read_file", $$"""{"path":"{{external.Replace("\\", "\\\\")}}"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-2", "edit_file", $$"""{"path":"{{external.Replace("\\", "\\\\")}}","old_text":"before","new_text":"after"}""")));
        chat.Enqueue(AgentScripts.Reply("Edited notes.txt."));
        chat.Enqueue(AgentScripts.Reply("Modified notes.txt from before to after; verification succeeded."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-general-edit",
            WorkspaceRoot = scratch,
            GeneralChat = true,
            AllowOutsideWorkspace = true,
            PermissionPolicy = new ToolPermissionPolicy
            {
                WorkspaceTrusted = true,
                RequireTrustedWorkspace = true,
                ProtectedPaths = AppSettingsDefaults.CreateDefaultProtectedPaths(),
            },
        };

        var result = await agent.RunAsync(new AgentTask
        {
            TaskId = "task-general-edit",
            UserRequest = "Change before to after in notes.txt.",
            ProviderId = "p",
            ModelId = "m",
        }, context);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, context.ToolInvocations.Count);
        Assert.All(context.ToolInvocations, item => Assert.True(item.Result.Success, item.Result.ErrorMessage));
        Assert.Equal("after\n", await File.ReadAllTextAsync(external));
        var change = Assert.Single(host.Changes.GetChanges(scratch));
        Assert.Equal(Path.GetFullPath(external).Replace('\\', '/'), change.RelativePath);
        Assert.Equal(FileChangeStatus.Verified, change.Status);

        var rollback = await host.Changes.RollbackChangeAsync(scratch, change.Id);
        Assert.True(rollback.Success, rollback.Message);
        Assert.Equal("before\n", await File.ReadAllTextAsync(external));
    }

    [Fact]
    public async Task RunAsync_GeneralChat_WithoutFullAccessFlagRejectsExternalFile()
    {
        using var host = new EditingTestHost();
        var scratch = Path.Combine(host.AppDataRoot, "general-workspace");
        Directory.CreateDirectory(scratch);
        var external = host.WorkspacePath("notes.txt");
        await File.WriteAllTextAsync(external, "secret");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "read_file", $$"""{"path":"{{external.Replace("\\", "\\\\")}}"}""")));
        chat.Enqueue(AgentScripts.Reply("Access was denied."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-general-restricted",
            WorkspaceRoot = scratch,
            GeneralChat = true,
        };

        var result = await agent.RunAsync(new AgentTask
        {
            TaskId = "task-general-restricted",
            UserRequest = "Read notes.txt.",
            ProviderId = "p",
            ModelId = "m",
        }, context);

        Assert.True(result.Succeeded, result.Error);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.False(invocation.Result.Success);
        Assert.Equal("access_denied", invocation.Result.ErrorCode);
        Assert.DoesNotContain("secret", invocation.Result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_GeneralChat_ExecutesApprovedInputToolAndRecordsApproval()
    {
        var inputTool = new FakeInputTool();
        using var host = new EditingTestHost(services => services.AddSingleton<ITool>(inputTool));
        var approvalTools = new List<string>();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "type_text", """{"text":"Hello"}""")));
        chat.Enqueue(AgentScripts.Reply("Typed Hello with approval."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-general-input",
            WorkspaceRoot = host.WorkspaceRoot,
            GeneralChat = true,
            ApprovalHandler = (request, _) =>
            {
                approvalTools.Add(request.ToolName);
                return Task.FromResult(ToolApprovalDecision.Allow);
            },
            PermissionPolicy = new ToolPermissionPolicy
            {
                ProtectedPaths = AppSettingsDefaults.CreateDefaultProtectedPaths(),
            },
        };

        var result = await agent.RunAsync(new AgentTask
        {
            TaskId = "task-general-input",
            UserRequest = "Type Hello.",
            ProviderId = "p",
            ModelId = "m",
        }, context);

        Assert.True(result.Succeeded, result.Error);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.Equal("type_text", invocation.ToolName);
        Assert.True(invocation.Result.Success, invocation.Result.ErrorMessage);
        Assert.Equal(1, inputTool.Executions);
        Assert.Equal(["type_text"], approvalTools);
        var announcedTools = Assert.IsAssignableFrom<IReadOnlyList<ToolDefinition>>(chat.Requests[0].Tools);
        Assert.Contains(announcedTools, tool => tool.Name == "type_text");
        Assert.Contains(announcedTools, tool => tool.Name == "read_file");
        Assert.DoesNotContain(announcedTools, tool => tool.Name == "build_project" || tool.Name == "run_tests");
    }

    [Fact]
    public async Task RunAsync_GeneralChat_DeniedInputToolIsReportedToModel()
    {
        var inputTool = new FakeInputTool();
        using var host = new EditingTestHost(services => services.AddSingleton<ITool>(inputTool));
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("call-1", "type_text", """{"text":"Hello"}""")));
        chat.Enqueue(AgentScripts.Reply("The type_text call was denied by the approval handler, so nothing was typed."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance, host.Changes);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var context = new AgentExecutionContext
        {
            TaskId = "task-general-denied",
            WorkspaceRoot = host.WorkspaceRoot,
            GeneralChat = true,
            ApprovalHandler = (_, _) => Task.FromResult(ToolApprovalDecision.Deny("test denial")),
            PermissionPolicy = new ToolPermissionPolicy
            {
                ProtectedPaths = AppSettingsDefaults.CreateDefaultProtectedPaths(),
            },
        };

        var result = await agent.RunAsync(new AgentTask
        {
            TaskId = "task-general-denied",
            UserRequest = "Type Hello.",
            ProviderId = "p",
            ModelId = "m",
        }, context);

        Assert.True(result.Succeeded, result.Error);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.Equal("type_text", invocation.ToolName);
        Assert.False(invocation.Result.Success);
        Assert.Equal("approval_denied", invocation.Result.ErrorCode);
        Assert.Contains("test denial", invocation.Result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, inputTool.Executions);
        var toolResultMessage = Assert.Single(chat.Requests[1].Messages, message => message.Role == ChatRole.Tool);
        Assert.Contains("test denial", toolResultMessage.Content, StringComparison.Ordinal);
    }

    private sealed class FakeObservationTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "list_windows",
            Description = "Fake desktop observation tool for general chat tests.",
            ParametersSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(ToolResult.Ok("[]", "[]"));
    }

    private sealed class FakeInputTool : ITool
    {
        public int Executions { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "type_text",
            Description = "Fake desktop typing tool for general chat tests.",
            ParametersSchemaJson = """{"type":"object","properties":{"text":{"type":"string"}},"additionalProperties":false}""",
        };

        public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
        {
            Executions++;
            return Task.FromResult(ToolResult.Ok("Typed text.", "Typed text."));
        }
    }
}
