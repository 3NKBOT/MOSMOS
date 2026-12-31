using MOSMOS.Core.Agents;
using Xunit;

namespace MOSMOS.Tests.Core;

public sealed class CustomAgentCatalogTests
{
    [Fact]
    public void Parse_ExtractsFrontMatterAndBody()
    {
        const string md = """
            ---
            name: reviewer
            role: Code Reviewer
            model: claude-sonnet
            tools: [read_file, search_files]
            ---
            Review all changes for correctness and edge cases.
            """;

        var agent = CustomAgentCatalog.Parse(md, "/repo/.mosmos/agents/reviewer.md");

        Assert.NotNull(agent);
        Assert.Equal("reviewer", agent.Name);
        Assert.Equal("Code Reviewer", agent.Role);
        Assert.Equal("claude-sonnet", agent.Model);
        Assert.Equal(["read_file", "search_files"], agent.Tools);
        Assert.Equal("Review all changes for correctness and edge cases.", agent.SystemPrompt);
    }

    [Fact]
    public void Parse_FallsBackToFilenameWhenNameOmitted()
    {
        const string md = "You are a concise documentation writer.";

        var agent = CustomAgentCatalog.Parse(md, "/repo/.mosmos/agents/docs-writer.md");

        Assert.NotNull(agent);
        Assert.Equal("docs-writer", agent.Name);
        Assert.Null(agent.Role);
        Assert.Null(agent.Model);
        Assert.Empty(agent.Tools);
        Assert.Equal("You are a concise documentation writer.", agent.SystemPrompt);
    }

    [Fact]
    public void Discover_WorkspaceOverridesUserLevel()
    {
        using var home = new TempDirectory();
        using var workspace = new TempDirectory();

        var userAgents = Path.Combine(home.Path, ".mosmos", "agents");
        var wsAgents = Path.Combine(workspace.Path, ".mosmos", "agents");
        Directory.CreateDirectory(userAgents);
        Directory.CreateDirectory(wsAgents);

        File.WriteAllText(Path.Combine(userAgents, "reviewer.md"), "---\nrole: User Reviewer\n---\nUser prompt");
        File.WriteAllText(Path.Combine(userAgents, "planner.md"), "User planner");
        File.WriteAllText(Path.Combine(wsAgents, "reviewer.md"), "---\nrole: Workspace Reviewer\n---\nWorkspace prompt");

        var discovered = CustomAgentCatalog.Discover(workspace.Path, home.Path);

        Assert.Equal(2, discovered.Count);
        var reviewer = Assert.Single(discovered, a => a.Name == "reviewer");
        Assert.Equal("Workspace Reviewer", reviewer.Role);
        Assert.Equal("Workspace prompt", reviewer.SystemPrompt);
        Assert.Contains(discovered, a => a.Name == "planner");
    }
}
