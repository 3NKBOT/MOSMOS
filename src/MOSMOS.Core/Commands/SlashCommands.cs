namespace MOSMOS.Core.Commands;

public sealed record SlashCommandDefinition(
    string Name,
    string Usage,
    string Description,
    bool RequiresArgument = false,
    bool AcceptsArgument = false,
    IReadOnlyList<string>? Aliases = null)
{
    public IReadOnlyList<string> EffectiveAliases => Aliases ?? [];

    public bool Matches(string name) =>
        string.Equals(Name, name, StringComparison.OrdinalIgnoreCase)
        || EffectiveAliases.Any(alias => string.Equals(alias, name, StringComparison.OrdinalIgnoreCase));
}

public sealed record SlashCommandParseResult(
    bool IsSlashCommand,
    bool IsKnown,
    SlashCommandDefinition? Command,
    string Name,
    string Argument)
{
    public static SlashCommandParseResult NotACommand { get; } =
        new(false, false, null, string.Empty, string.Empty);
}

/// <summary>Built-in composer slash commands. Kept in Core so parsing and catalog behavior can be unit tested.</summary>
public static class SlashCommandCatalog
{
    private static readonly IReadOnlyList<SlashCommandDefinition> Definitions =
    [
        new("help", "/help", "Show the available slash commands"),
        new("new", "/new", "Start a new chat in the current project"),
        new("clear", "/clear", "Clear the messages in this conversation"),
        new("build", "/build", "Switch to Build mode (inspect, edit files, build/test, and run approved tools)"),
        new("plan", "/plan", "Switch to Plan mode (read-only planning)"),
        new("trust", "/trust", "Turn workspace trust on or off"),
        new("access", "/access", "Turn Full access on or off", Aliases: ["full"]),
        new("settings", "/settings", "Open Settings"),
        new("files", "/files", "Show or hide the workspace files panel"),
        new("search", "/search <query>", "Search the workspace for text", RequiresArgument: true, AcceptsArgument: true),
        new("problems", "/problems", "Show or hide the Problems panel"),
        new("editor", "/editor [path]", "Open the source editor, optionally at a file", AcceptsArgument: true),
        new("changes", "/changes", "Open the change history and diff viewer"),
        new("checkpoints", "/checkpoints", "Open checkpoint history and restore a snapshot"),
        new("memory", "/memory", "Manage project memory, task plans and injected context", Aliases: ["context"]),
        new("compact", "/compact [focus]", "Summarize earlier conversation to free context", AcceptsArgument: true),
        new("include", "/include <path>", "Attach a file or image (workspace or external) to the next message", RequiresArgument: true, AcceptsArgument: true),
    ];

    public static IReadOnlyList<SlashCommandDefinition> All => Definitions;

    public static SlashCommandDefinition? Find(string name) =>
        string.IsNullOrWhiteSpace(name) ? null : Definitions.FirstOrDefault(definition => definition.Matches(name.Trim()));

    public static IReadOnlyList<SlashCommandDefinition> Suggest(string? prefix, int limit = 8)
    {
        if (string.IsNullOrEmpty(prefix) || prefix[0] != '/')
        {
            return [];
        }

        var token = prefix[1..];
        if (token.Any(char.IsWhiteSpace))
        {
            return [];
        }

        return Definitions
            .Where(definition => definition.Matches(token) || definition.Name.StartsWith(token, StringComparison.OrdinalIgnoreCase)
                || definition.EffectiveAliases.Any(alias => alias.StartsWith(token, StringComparison.OrdinalIgnoreCase)))
            .Take(Math.Max(1, limit))
            .ToArray();
    }

    public static string FormatHelp()
    {
        var width = Definitions.Max(definition => definition.Usage.Length);
        var lines = Definitions.Select(definition => $"{definition.Usage.PadRight(width)}  {definition.Description}");
        return "Slash commands:\n" + string.Join('\n', lines);
    }
}

public static class SlashCommandParser
{
    public static SlashCommandParseResult Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return SlashCommandParseResult.NotACommand;
        }

        var text = input.TrimStart();
        if (text.Length < 2 || text[0] != '/')
        {
            return SlashCommandParseResult.NotACommand;
        }

        var end = 1;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        var name = text[1..end];
        if (name.Length == 0 || name.Any(char.IsControl))
        {
            return SlashCommandParseResult.NotACommand;
        }

        var argument = end < text.Length ? text[end..].Trim() : string.Empty;
        var command = SlashCommandCatalog.Find(name);
        return new SlashCommandParseResult(true, command is not null, command, name.ToLowerInvariant(), argument);
    }
}
