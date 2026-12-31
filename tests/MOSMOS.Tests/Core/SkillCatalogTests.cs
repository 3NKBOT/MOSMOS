using MOSMOS.Core.Agents;
using MOSMOS.Core.Skills;
using MOSMOS.Models;

namespace MOSMOS.Tests.Core;

public sealed class SkillCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mosmos-skills-tests-" + Guid.NewGuid().ToString("N"));

    public SkillCatalogTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void LoadAvailable_ParsesFrontMatterAndBodyFromWorkspaceSkill()
    {
        var skillFile = WriteSkill(".agents/skills/release-notes/SKILL.md", """
            ---
            name: Release Notes
            description: "Draft concise release notes from merged changes."
            ---
            # Release notes

            1. Group changes by user impact.
            2. Mention verification status.
            """);

        var skills = new SkillCatalog().LoadAvailable(_root, CreateUserHome());

        var skill = Assert.Single(skills);
        Assert.Equal("Release Notes", skill.Name);
        Assert.Equal("Draft concise release notes from merged changes.", skill.Description);
        Assert.Contains("Group changes by user impact.", skill.Instructions, StringComparison.Ordinal);
        Assert.Equal(Path.GetFullPath(skillFile), skill.SourcePath);
    }

    [Fact]
    public void LoadAvailable_FallsBackToFolderNameAndFirstLineWhenFrontMatterIsMissing()
    {
        WriteSkill(".claude/skills/code-review/SKILL.md", """
            # Code review checklist
            Look for boundary condition bugs first.
            """);

        var skills = new SkillCatalog().LoadAvailable(_root, CreateUserHome());

        var skill = Assert.Single(skills);
        Assert.Equal("code-review", skill.Name);
        Assert.Equal("Code review checklist", skill.Description);
        Assert.Contains("boundary condition bugs", skill.Instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadAvailable_WorkspaceSkillOverridesSameNamedUserSkill()
    {
        var home = CreateUserHome();
        WriteFile(home, ".agents/skills/deploy/SKILL.md", "---\nname: deploy\ndescription: User deploy\n---\nUSER INSTRUCTIONS\n");
        WriteSkill(".agents/skills/deploy/SKILL.md", "---\nname: deploy\ndescription: Workspace deploy\n---\nWORKSPACE INSTRUCTIONS\n");

        var skills = new SkillCatalog().LoadAvailable(_root, home);

        var skill = Assert.Single(skills);
        Assert.Equal("Workspace deploy", skill.Description);
        Assert.Contains("WORKSPACE INSTRUCTIONS", skill.Instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadAvailable_IncludesUserSkillsAndFlatMarkdownFiles()
    {
        var home = CreateUserHome();
        WriteFile(home, ".agents/skills/testing/SKILL.md", "---\nname: testing\ndescription: Write tests\n---\nAlways run tests.\n");
        WriteSkill(".mosmos/skills/quick.md", "Quick task notes.\n");

        var skills = new SkillCatalog().LoadAvailable(_root, home);

        Assert.Equal(2, skills.Count);
        Assert.Contains(skills, skill => skill.Name == "testing" && skill.Description == "Write tests");
        Assert.Contains(skills, skill => skill.Name == "quick" && skill.Instructions.Contains("Quick task notes.", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadAvailable_SkipsEmptyMalformedAndMissingDirectories()
    {
        WriteSkill(".agents/skills/empty/SKILL.md", "---\nname: empty\n---\n   \n");
        WriteSkill(".agents/skills/broken/SKILL.md", "---\nname: broken\nno closing marker\n");

        var skills = new SkillCatalog().LoadAvailable(Path.Combine(_root, "does-not-exist"), CreateUserHome());

        Assert.Empty(skills);
        Assert.Null(SkillCatalog.ParseSkillFile(Path.Combine(_root, "missing.md")));
        Assert.DoesNotContain(skills, skill => skill.Name == "empty");
    }

    [Fact]
    public void PlannerBuildSystemPrompt_AppendsSelectedSkillsOnlyWhenPresent()
    {
        var planner = new DefaultAgentPlanner();
        var context = new AgentExecutionContext { TaskId = "task", WorkspaceRoot = _root };
        var baseTask = new AgentTask
        {
            UserRequest = "Review this change.",
            ProviderId = "p",
            ModelId = "m",
        };
        var withSkill = baseTask with
        {
            Skills =
            [
                new Skill
                {
                    Name = "code-review",
                    Description = "Review checklist.",
                    Instructions = "Check null handling and error paths.",
                },
            ],
        };

        var withoutSkills = planner.BuildSystemPrompt(baseTask, context);
        var prompt = planner.BuildSystemPrompt(withSkill, context);

        Assert.DoesNotContain("Selected skills", withoutSkills, StringComparison.Ordinal);
        Assert.Contains("Selected skills", prompt, StringComparison.Ordinal);
        Assert.Contains("### Skill: code-review", prompt, StringComparison.Ordinal);
        Assert.Contains("Check null handling and error paths.", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Combine_AppendsSkillsToUserPromptAndReturnsPromptWhenNoSkills()
    {
        var skills = new[] { new Skill { Name = "s", Instructions = "Do the thing." } };

        Assert.Equal("", SkillPromptFormatter.Combine(null, null));
        Assert.Equal("Base", SkillPromptFormatter.Combine("Base", null));
        Assert.Equal(SkillPromptFormatter.Format(skills), SkillPromptFormatter.Combine("  ", skills));

        var combined = SkillPromptFormatter.Combine("Base", skills);
        Assert.StartsWith("Base", combined, StringComparison.Ordinal);
        Assert.Contains("Do the thing.", combined, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private string CreateUserHome() => Path.Combine(_root, "user-home");

    private string WriteSkill(string relative, string content)
    {
        WriteFile(_root, relative, content);
        return Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
