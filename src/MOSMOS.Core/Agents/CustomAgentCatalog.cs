namespace MOSMOS.Core.Agents;

/// <summary>
/// A custom agent definition loaded from a markdown file with optional YAML front matter
/// (<c>name</c>, <c>role</c>, <c>model</c>, <c>tools</c>) in <c>.mosmos/agents/*.md</c>.
/// </summary>
public sealed record CustomAgentDefinition
{
    public required string Name { get; init; }
    public string? Role { get; init; }
    public string? Model { get; init; }
    public IReadOnlyList<string> Tools { get; init; } = [];
    public required string SystemPrompt { get; init; }
    public required string SourcePath { get; init; }
}

/// <summary>
/// Discovers and parses markdown-defined custom agents from <c>.mosmos/agents/*.md</c>
/// (workspace-level overrides user-level).
/// </summary>
public static class CustomAgentCatalog
{
    public static IReadOnlyList<CustomAgentDefinition> Discover(string? workspaceRoot, string? userHome = null)
    {
        var byName = new Dictionary<string, CustomAgentDefinition>(StringComparer.OrdinalIgnoreCase);

        var home = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHome;

        if (!string.IsNullOrWhiteSpace(home))
        {
            LoadDirectory(Path.Combine(home, ".mosmos", "agents"), byName);
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            LoadDirectory(Path.Combine(workspaceRoot, ".mosmos", "agents"), byName);
        }

        return byName.Values
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static CustomAgentDefinition? Parse(string markdown, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return null;
        }

        var defaultName = Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(defaultName))
        {
            return null;
        }

        string? name = null;
        string? role = null;
        string? model = null;
        var tools = new List<string>();
        var body = markdown.Trim();

        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            var endIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            if (endIdx < 0 && normalized.EndsWith("\n---", StringComparison.Ordinal))
            {
                endIdx = normalized.Length - 4;
            }

            if (endIdx >= 4)
            {
                var frontMatter = normalized[4..endIdx];
                body = normalized[(endIdx + 4)..].TrimStart('\n').Trim();

                foreach (var rawLine in frontMatter.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith('#'))
                    {
                        continue;
                    }

                    var colon = line.IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }

                    var key = line[..colon].Trim().ToLowerInvariant();
                    var value = line[(colon + 1)..].Trim().Trim('"', '\'');

                    switch (key)
                    {
                        case "name" when !string.IsNullOrWhiteSpace(value):
                            name = value;
                            break;
                        case "role" when !string.IsNullOrWhiteSpace(value):
                            role = value;
                            break;
                        case "model" when !string.IsNullOrWhiteSpace(value):
                            model = value;
                            break;
                        case "tools" when !string.IsNullOrWhiteSpace(value):
                            var trimmed = value.Trim('[', ']');
                            foreach (var item in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            {
                                var clean = item.Trim('"', '\'');
                                if (!string.IsNullOrWhiteSpace(clean))
                                {
                                    tools.Add(clean);
                                }
                            }
                            break;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        return new CustomAgentDefinition
        {
            Name = name ?? defaultName,
            Role = role,
            Model = model,
            Tools = tools,
            SystemPrompt = body,
            SourcePath = sourcePath,
        };
    }

    private static void LoadDirectory(string directory, Dictionary<string, CustomAgentDefinition> byName)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*.md", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var content = File.ReadAllText(file);
                var parsed = Parse(content, file);
                if (parsed is not null)
                {
                    byName[parsed.Name] = parsed;
                }
            }
            catch
            {
                // Ignore unreadable agent files.
            }
        }
    }
}
