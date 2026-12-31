using MOSMOS.Core.Agents;
using MOSMOS.Models;

namespace MOSMOS.Tests.Agents;

public sealed class AutonomousCodingCapabilitiesTests
{
    [Fact]
    public void BuildSystemPrompt_InjectsWorkspaceCapabilitiesAndAntiAssumedRestrictionRule()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var planner = new DefaultAgentPlanner();
        var task = new AgentTask
        {
            TaskId = "t1",
            UserRequest = "Update the UI",
            ProviderId = "mock",
            ModelId = "mock-model",
        };
        var context = new AgentExecutionContext
        {
            TaskId = "t1",
            WorkspaceRoot = temp.Path,
        };

        var prompt = planner.BuildSystemPrompt(task, context);

        Assert.Contains("Workspace capabilities:", prompt);
        Assert.Contains("Never assume source code is protected, compiled-only, or unmodifiable", prompt);
    }
}
