using System.Text.Json;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Core.Abstractions;
using MOSMOS.Infrastructure.Processes;
using MOSMOS.Tools;
using MOSMOS.Tools.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Core;

public sealed class AutomaticVerificationTests
{
    [Fact]
    public async Task RealDotnetBuildFailureIsRepairedAndTestsRun()
    {
        using var host = new EditingTestHost(services =>
        {
            services.AddSingleton<IProcessRunner, ProcessRunner>();
            services.AddSingleton<ITool, BuildProjectTool>();
            services.AddSingleton<ITool, RunTestsTool>();
        });
        await File.WriteAllTextAsync(host.WorkspacePath("Demo.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(host.WorkspacePath("NuGet.Config"), """
            <configuration><packageSources><clear /></packageSources></configuration>
            """);
        await File.WriteAllTextAsync(host.WorkspacePath("DemoTests.cs"), """
            using Xunit;
            public class DemoTests { [Fact] public void ValueIsOne() => Assert.Equal(1, new Demo().Value); }
            """);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("create", "create_file",
            """{"path":"Demo.cs","content":"public class Demo { public int Value => missing; }"}""")));
        chat.Enqueue(AgentScripts.Reply("Created Demo.cs."));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("read", "read_file", """{"path":"Demo.cs"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("edit", "replace_text",
            """{"path":"Demo.cs","search_text":"missing","replacement":"1"}""")));
        chat.Enqueue(AgentScripts.Reply("Updated Demo.cs."));
        chat.Enqueue(AgentScripts.Reply("The build and tests completed."));
        var loop = new AgentExecutionLoop(chat, host.Dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var context = new AgentExecutionContext { TaskId = "real", WorkspaceRoot = host.WorkspaceRoot, AutoVerifyBuildAndTests = true };
        var result = await new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance).RunAsync(
            new AgentTask { UserRequest = "Create Demo", ProviderId = "local", ModelId = "test" }, context);

        Assert.True(result.Succeeded, result.Error);
        var builds = context.ToolInvocations.Where(record => record.ToolName == "build_project").ToArray();
        Assert.Equal(2, builds.Length);
        Assert.False(builds[0].Result.Success);
        Assert.True(builds[1].Result.Success, builds[1].Result.ErrorMessage);
        var tests = Assert.Single(context.ToolInvocations, record => record.ToolName == "run_tests");
        Assert.True(tests.Result.Success, tests.Result.ErrorMessage);
        Assert.Contains("Passed:     1", tests.Result.Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("build_project")]
    [InlineData("run_tests")]
    public async Task FailedVerificationRequestsRepairAndRechecks(string failingTool)
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var dispatcher = new VerificationDispatcher(host.Dispatcher, failingTool);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("create", "create_file",
            """{"path":"Demo.cs","content":"public class Demo { }"}""")));
        chat.Enqueue(AgentScripts.Reply("Created Demo.cs."));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("read", "read_file", """{"path":"Demo.cs"}""")));
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("edit", "replace_text",
            """{"path":"Demo.cs","search_text":"{ }","replacement":"{ public int Value => 1; }"}""")));
        chat.Enqueue(AgentScripts.Reply("Updated Demo.cs."));
        chat.Enqueue(AgentScripts.Reply("Build and tests passed."));
        var loop = new AgentExecutionLoop(chat, dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);
        var result = await agent.RunAsync(new AgentTask
        {
            UserRequest = "Create Demo", ProviderId = "local", ModelId = "test"
        }, new AgentExecutionContext { TaskId = "test", WorkspaceRoot = host.WorkspaceRoot, AutoVerifyBuildAndTests = true });

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("Value", await File.ReadAllTextAsync(host.WorkspacePath("Demo.cs")));
        Assert.Equal(2, dispatcher.Calls.Count(name => name == "build_project"));
        Assert.Contains("run_tests", dispatcher.Calls);
        Assert.Contains(chat.Requests.SelectMany(r => r.Messages),
            m => m.Content.Contains("example diagnostic", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnrepairedFailureCannotComplete()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var dispatcher = new VerificationDispatcher(host.Dispatcher, "build_project", alwaysFail: true);
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("create", "create_file", """{"path":"Demo.cs","content":"broken"}""")));
        chat.Enqueue(AgentScripts.Reply("Created Demo.cs."));
        chat.Enqueue(AgentScripts.Reply("Done."));
        chat.Enqueue(AgentScripts.Reply("Done."));
        var loop = new AgentExecutionLoop(chat, dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var result = await new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance).RunAsync(
            new AgentTask { UserRequest = "Create Demo", ProviderId = "local", ModelId = "test" },
            new AgentExecutionContext { TaskId = "test", WorkspaceRoot = host.WorkspaceRoot, AutoVerifyBuildAndTests = true });
        Assert.False(result.Succeeded);
        Assert.Contains("example diagnostic", result.Error);
        Assert.Single(dispatcher.Calls);
    }

    [Fact]
    public async Task NestedProjectIsSelectedForAutomaticVerification()
    {
        using var host = new EditingTestHost();
        Directory.CreateDirectory(host.WorkspacePath("src"));
        await File.WriteAllTextAsync(host.WorkspacePath("src/Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var dispatcher = new VerificationDispatcher(host.Dispatcher, "unused");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("create", "create_file",
            """{"path":"Demo.cs","content":"public class Demo { }"}""")));
        chat.Enqueue(AgentScripts.Reply("Created Demo.cs."));
        chat.Enqueue(AgentScripts.Reply("Verified."));
        var loop = new AgentExecutionLoop(chat, dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var context = new AgentExecutionContext { TaskId = "nested", WorkspaceRoot = host.WorkspaceRoot, AutoVerifyBuildAndTests = true };

        var result = await new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance).RunAsync(
            new AgentTask { UserRequest = "Create Demo", ProviderId = "local", ModelId = "test" }, context);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["build_project", "run_tests"], dispatcher.Calls);
        Assert.Equal(2, dispatcher.CallArguments.Count);
        Assert.All(dispatcher.CallArguments, arguments =>
            Assert.Equal("src/Demo.csproj", JsonDocument.Parse(arguments).RootElement.GetProperty("target").GetString()));
    }

    [Fact]
    public async Task AutomaticVerification_IgnoresEditsToNonDotNetFiles()
    {
        using var host = new EditingTestHost();
        await File.WriteAllTextAsync(host.WorkspacePath("Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var dispatcher = new VerificationDispatcher(host.Dispatcher, "unused");
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("", new ToolCall("create", "create_file",
            """{"path":"login.html","content":"<html><body>Login</body></html>"}""")));
        chat.Enqueue(AgentScripts.Reply("Created login.html as a static HTML page."));
        var loop = new AgentExecutionLoop(chat, dispatcher, new DefaultAgentPlanner(), NullLogger<AgentExecutionLoop>.Instance);
        var context = new AgentExecutionContext { TaskId = "html", WorkspaceRoot = host.WorkspaceRoot, AutoVerifyBuildAndTests = true };

        var result = await new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance).RunAsync(
            new AgentTask { UserRequest = "Create a login page", ProviderId = "local", ModelId = "test" }, context);

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(dispatcher.Calls);
        var invocation = Assert.Single(context.ToolInvocations);
        Assert.Equal("create_file", invocation.ToolName);
        Assert.True(invocation.Result.Success, invocation.Result.ErrorMessage);
    }

    private sealed class VerificationDispatcher(IToolDispatcher inner, string failingTool, bool alwaysFail = false) : IToolDispatcher
    {
        public List<string> Calls { get; } = [];
        public List<string> CallArguments { get; } = [];
        public IReadOnlyList<ToolDefinition> GetTools() => inner.GetTools().Concat(
            new[] { "build_project", "run_tests" }.Select(name => new ToolDefinition
            {
                Name = name, Description = name, ParametersSchemaJson = "{}"
            })).ToArray();

        public ToolCallValidation Validate(ToolCall call) =>
            call.Name is "build_project" or "run_tests" ? ToolCallValidation.Valid : inner.Validate(call);

        public Task<ToolResult> DispatchAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            if (call.Name is not ("build_project" or "run_tests"))
                return inner.DispatchAsync(call, context, cancellationToken);
            var failedBefore = Calls.Contains(failingTool);
            Calls.Add(call.Name);
            CallArguments.Add(call.ArgumentsJson);
            return Task.FromResult(call.Name == failingTool && (alwaysFail || !failedBefore)
                ? ToolResult.Fail("failed", "example diagnostic")
                : ToolResult.Ok("passed", "passed"));
        }
    }
}
