namespace MOSMOS.Models;

/// <summary>
/// One reusable instruction pack ("skill") discovered from a SKILL.md file. Selected skills are layered into the
/// system prompt for a task without modifying the user's configured prompt.
/// </summary>
public sealed record Skill
{
    /// <summary>Normalized display/identifier parsed from frontmatter <c>name</c> or the containing folder name.</summary>
    public required string Name { get; init; }

    public string Description { get; init; } = string.Empty;

    /// <summary>Markdown instructions from the SKILL.md body.</summary>
    public required string Instructions { get; init; }

    /// <summary>Absolute path of the SKILL.md file this skill was loaded from.</summary>
    public string? SourcePath { get; init; }
}
