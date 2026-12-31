using System.Text.RegularExpressions;

namespace MOSMOS.Core.Agents;

/// <summary>The file-writing tool the model appears to be about to call, and the target file when known.</summary>
public sealed record FileCreationIntent(string ToolName, string Path);

/// <summary>
/// Infers an in-progress file creation or edit from streamed model reasoning. Some local providers (notably Ollama)
/// only deliver a complete tool call after the model has finished generating every argument, which can take minutes
/// for large files. The UI feeds reasoning text here so it can show a pending "Creating file" row with a loading
/// icon while the model is still working, before the real tool call arrives.
/// </summary>
public static class FileCreationIntentDetector
{
    public const string CreateFileTool = "create_file";
    public const string WriteFileTool = "write_file";

    private const string FileNamePattern =
        @"(?<![A-Za-z0-9_])(?:[A-Za-z]:[\\/])?(?:[A-Za-z0-9_.\-]+[\\/])*[A-Za-z0-9_\-]+\.(?:html?|css|scss|sass|less|jsx?|mjs|cjs|tsx?|json|md|markdown|txt|py|cs|csproj|sln|slnx|java|kt|kts|cpp|cc|cxx|hpp|hh|h|xml|xaml|ya?ml|svg|sql|sh|bat|cmd|ps1|toml|ini|cfg|conf|vue|svelte|php|rb|go|rs|lock|env)(?![A-Za-z0-9_])";

    private static readonly Regex ToolMentionRegex = new(
        @"\b(?<tool>create_file|write_file|edit_file|replace_text|apply_patch)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ActionRegex = new(
        @"\b(?<verb>create|write|save|generate|overwrite|make|build|edit|modify|update|improve|redesign|restyle|rewrite|refactor|fix|patch|replace|add|insert|append|remove|delete|drop|expand|enhance|polish|tweak|adjust|change)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FileNameRegex = new(
        FileNamePattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Generic words that only imply a file change when the thought also names what is being changed.</summary>
    private static readonly Regex ChangeTargetRegex = new(
        @"\b(?<target>(?:files?|pages?|html|css|styles?|stylesheets?|scripts?|sections?|footers?|headers?|navbars?|hero|forms?|layouts?|documents?|docs?|websites?|sites?|readme|components?|buttons?|menus?|modals?|cards?|grids?|themes?|markup|templates?))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Verbs that edit existing content rather than creating it; used only for choosing the tool name.</summary>
    private static readonly HashSet<string> ModificationVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "write", "save", "overwrite", "edit", "modify", "update", "improve", "redesign", "restyle", "rewrite", "refactor", "fix", "patch",
        "replace", "add", "insert", "append", "remove", "delete", "drop", "expand", "enhance", "polish", "tweak",
        "adjust", "change",
    };

    /// <summary>
    /// Returns the latest file-change intent mentioned in <paramref name="reasoningText"/>, or null when the text
    /// does not indicate that a file is about to be created or changed. Null means "no change", so callers should
    /// keep showing any pending row already created from earlier reasoning.
    /// </summary>
    public static FileCreationIntent? Detect(string? reasoningText)
    {
        if (string.IsNullOrWhiteSpace(reasoningText))
        {
            return null;
        }

        var tool = LatestToolMention(reasoningText);
        var action = LatestActionMention(reasoningText);
        if (tool is null)
        {
            return action?.Intent;
        }

        if (action is null)
        {
            return tool.Intent;
        }

        if (action.Index < tool.Index)
        {
            return tool.Intent;
        }

        // "use create_file to write index.html": the later action supplies the path, but the named tool in the same
        // thought ("create_file") is the one the model is about to call.
        var path = !string.IsNullOrEmpty(action.Intent.Path) ? action.Intent.Path : tool.Intent.Path;
        var toolName = action.Index - tool.Index <= 80
            ? tool.Intent.ToolName
            : action.Intent.ToolName;
        return new FileCreationIntent(toolName, path);
    }

    private static Candidate? LatestToolMention(string text)
    {
        Candidate? latest = null;
        foreach (Match match in ToolMentionRegex.Matches(text))
        {
            var toolName = match.Groups["tool"].Value.ToLowerInvariant();
            // Prefer a file name mentioned shortly after the tool name, then one shortly before it.
            var afterStart = match.Index + match.Length;
            var afterLength = Math.Min(text.Length - afterStart, 160);
            var path = afterLength > 0
                ? FirstFileName(text.Substring(afterStart, afterLength))
                : null;
            if (path is null)
            {
                var beforeStart = Math.Max(0, match.Index - 120);
                path = LastFileName(text.Substring(beforeStart, match.Index - beforeStart));
            }

            latest = new Candidate(match.Index, new FileCreationIntent(toolName, path ?? string.Empty));
        }

        return latest;
    }

    private static Candidate? LatestActionMention(string text)
    {
        Candidate? latest = null;
        foreach (Match match in ActionRegex.Matches(text))
        {
            var regionLength = Math.Min(text.Length - match.Index, 200);
            var region = text.Substring(match.Index, regionLength);
            var fileMatch = FileNameRegex.Match(region);
            var targetMatch = ChangeTargetRegex.Match(region);

            string? path = null;
            if (fileMatch.Success && fileMatch.Index <= 180)
            {
                path = fileMatch.Value;
            }
            else if (!targetMatch.Success || targetMatch.Index > 150)
            {
                // "make a plan" or "build the project" alone is not a file creation.
                continue;
            }

            var verb = match.Groups["verb"].Value.ToLowerInvariant();
            var toolName = ModificationVerbs.Contains(verb) ? WriteFileTool : CreateFileTool;
            latest = new Candidate(match.Index, new FileCreationIntent(toolName, path ?? string.Empty));
        }

        return latest;
    }

    private static string? FirstFileName(string text)
    {
        var match = FileNameRegex.Match(text);
        return match.Success ? match.Value : null;
    }

    private static string? LastFileName(string text)
    {
        string? last = null;
        foreach (Match match in FileNameRegex.Matches(text))
        {
            last = match.Value;
        }

        return last;
    }

    private sealed record Candidate(int Index, FileCreationIntent Intent);
}
