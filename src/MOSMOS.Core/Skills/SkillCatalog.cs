using System.Text;
using MOSMOS.Models;

namespace MOSMOS.Core.Skills;

/// <summary>
/// Discovers reusable skill instruction packs from conventional folders. Workspace skills override user-level skills
/// with the same name. Parsing is defensive: malformed or unreadable files are skipped instead of failing chat.
/// </summary>
public sealed class SkillCatalog
{
    private const int MaxSkillFileCharacters = 256 * 1024;

    private static readonly string[] RelativeSkillDirectories =
    [
        ".mosmos/skills",
        ".agents/skills",
        ".claude/skills",
    ];

    /// <summary>
    /// Loads all available skills. <paramref name="userHome"/> defaults to the current user's profile directory and is
    /// injectable so tests never depend on real user folders.
    /// </summary>
    public IReadOnlyList<Skill> LoadAvailable(string? workspaceRoot, string? userHome = null)
    {
        var skills = new Dictionary<string, Skill>(StringComparer.OrdinalIgnoreCase);

        var home = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHome;
        if (!string.IsNullOrWhiteSpace(home))
        {
            LoadRoot(skills, home, overwrite: false);
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            // Workspace skills intentionally override same-named user skills.
            LoadRoot(skills, workspaceRoot, overwrite: true);
        }

        return skills.Values
            .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(skill => skill.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Parses one SKILL.md file. Returns null when the file cannot be read or contains no instructions.</summary>
    public static Skill? ParseSkillFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        string text;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxSkillFileCharacters * 4L)
            {
                return null;
            }

            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var fileName = Path.GetFileNameWithoutExtension(path);
        var fallbackName = string.Equals(fileName, "SKILL", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileName(Path.GetDirectoryName(path))
            : fileName;
        if (string.IsNullOrWhiteSpace(fallbackName))
        {
            fallbackName = fileName;
        }

        var name = fallbackName.Trim();
        var description = string.Empty;
        var body = text.Trim();

        if (TrySplitFrontMatter(text, out var frontMatter, out var remainder))
        {
            foreach (var rawLine in frontMatter.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = rawLine.IndexOf(':');
                if (separator <= 0)
                {
                    continue;
                }

                var key = rawLine[..separator].Trim().ToLowerInvariant();
                var value = Unquote(rawLine[(separator + 1)..].Trim());
                if (key == "name" && !string.IsNullOrWhiteSpace(value))
                {
                    name = value;
                }
                else if (key == "description" && !string.IsNullOrWhiteSpace(value))
                {
                    description = value;
                }
            }

            body = remainder.Trim();
        }

        if (body.Length == 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            description = DeriveDescription(body);
        }

        return new Skill
        {
            Name = string.IsNullOrWhiteSpace(name) ? "skill" : name,
            Description = description,
            Instructions = body,
            SourcePath = Path.GetFullPath(path),
        };
    }

    private static void LoadRoot(Dictionary<string, Skill> skills, string root, bool overwrite)
    {
        foreach (var relative in RelativeSkillDirectories)
        {
            var directory = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(directory))
            {
                continue;
            }

            foreach (var skill in LoadDirectory(directory))
            {
                if (overwrite || !skills.ContainsKey(skill.Name))
                {
                    skills[skill.Name] = skill;
                }
            }
        }
    }

    private static IEnumerable<Skill> LoadDirectory(string directory)
    {
        IEnumerable<string> files;
        try
        {
            // Flat markdown files directly inside the skills folder.
            var flat = Directory.EnumerateFiles(directory, "*.md", SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);
            // Standard folder-per-skill layout containing SKILL.md.
            var nested = Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(folder => Path.Combine(folder, "SKILL.md"))
                .Where(File.Exists);
            files = flat.Concat(nested);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            yield break;
        }

        foreach (var file in files)
        {
            var skill = ParseSkillFile(file);
            if (skill is not null)
            {
                yield return skill;
            }
        }
    }

    private static bool TrySplitFrontMatter(string text, out string frontMatter, out string remainder)
    {
        frontMatter = string.Empty;
        remainder = text;

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return false;
        }

        var end = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end < 0)
        {
            return false;
        }

        frontMatter = normalized[4..end];
        var after = end + 4;
        if (after < normalized.Length && normalized[after] == '\n')
        {
            after++;
        }

        remainder = normalized[after..];
        return true;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Trim();
        }

        return value;
    }

    private static string DeriveDescription(string body)
    {
        foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim().TrimStart('#', '-', '*', '>', ' ').Trim();
            if (line.Length == 0)
            {
                continue;
            }

            return line.Length <= 160 ? line : line[..160].TrimEnd() + "...";
        }

        return string.Empty;
    }
}

/// <summary>Formats selected skills as a deterministic prompt section shared by agent and chat requests.</summary>
public static class SkillPromptFormatter
{
    public static string Format(IReadOnlyList<Skill>? skills)
    {
        if (skills is null || skills.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        builder.AppendLine("## Selected skills");
        builder.AppendLine("Apply the following skill instructions when they are relevant to the user's request. They do not override the workspace rules above.");
        foreach (var skill in skills)
        {
            builder.AppendLine();
            builder.Append("### Skill: ").AppendLine(skill.Name);
            if (!string.IsNullOrWhiteSpace(skill.Description))
            {
                builder.AppendLine(skill.Description.Trim());
            }

            builder.AppendLine(skill.Instructions.Trim());
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>Combines an optional user system prompt with the selected skills section.</summary>
    public static string Combine(string? systemPrompt, IReadOnlyList<Skill>? skills)
    {
        var skillSection = Format(skills);
        var prompt = systemPrompt?.Trim() ?? string.Empty;
        if (skillSection.Length == 0)
        {
            return prompt;
        }

        if (prompt.Length == 0)
        {
            return skillSection;
        }

        return prompt + Environment.NewLine + Environment.NewLine + skillSection;
    }
}
