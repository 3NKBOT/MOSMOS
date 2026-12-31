using MOSMOS.Core.Agents;

namespace MOSMOS.Tests.Core;

public sealed class RepositoryInstructionsPromptTests
{
    [Fact]
    public void Planner_AppendsRepositoryInstructionsBeforeUserInstructions()
    {
        var planner = new DefaultAgentPlanner();
        var context = new AgentExecutionContext { TaskId = "task", WorkspaceRoot = @"C:\work" };
        var task = new AgentTask
        {
            UserRequest = "Implement the feature.",
            ProviderId = "p",
            ModelId = "m",
            SystemPrompt = "Be concise.",
            RepositoryInstructions = "<repository_instructions path=\"AGENTS.md\">\nUse tabs for indentation.\n</repository_instructions>",
        };

        var prompt = planner.BuildSystemPrompt(task, context);
        var withoutInstructions = planner.BuildSystemPrompt(task with { RepositoryInstructions = null }, context);

        Assert.Contains("Repository instructions (loaded automatically from the workspace", prompt, StringComparison.Ordinal);
        Assert.Contains("<repository_instructions path=\"AGENTS.md\">", prompt, StringComparison.Ordinal);
        Assert.Contains("Use tabs for indentation.", prompt, StringComparison.Ordinal);
        var repositoryIndex = prompt.IndexOf("Repository instructions", StringComparison.Ordinal);
        var userIndex = prompt.IndexOf("Additional user instructions", StringComparison.Ordinal);
        Assert.True(repositoryIndex > 0 && userIndex > repositoryIndex);
        Assert.DoesNotContain("Repository instructions", withoutInstructions, StringComparison.Ordinal);
    }
}
