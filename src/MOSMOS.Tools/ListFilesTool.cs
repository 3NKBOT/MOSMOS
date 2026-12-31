using System.Text;
using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools;

/// <summary>Lists files and directories. Read-only.</summary>
public sealed class ListFilesTool : ToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "path", "recursive", "max_depth", "include_ignored", "max_entries",
    };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Directory to list, relative to the workspace root or an absolute path. Defaults to '.'." },
            "recursive": { "type": "boolean", "description": "List entries in subdirectories as well. Defaults to false." },
            "max_depth": { "type": "integer", "minimum": 1, "maximum": 10, "description": "How many directory levels below the starting directory to descend when recursive is true. Defaults to 4." },
            "include_ignored": { "type": "boolean", "description": "Include folders that are skipped by default (.git, node_modules, bin, obj, dist, build, target, vendor, packages and similar). Defaults to false." },
            "max_entries": { "type": "integer", "minimum": 1, "maximum": 1000, "description": "Maximum number of entries to return. Defaults to 200." }
          },
          "additionalProperties": false
        }
        """;

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "list_files",
        Description = "List files and directories inside the authorized workspace. Directories end with '/'. Use recursive=true to see nested entries.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("path", out _, out error)
            || !args.TryGetBool("recursive", false, out _, out error)
            || !args.TryGetInt("max_depth", 4, out var maxDepth, out error)
            || !args.TryGetBool("include_ignored", false, out _, out error)
            || !args.TryGetInt("max_entries", 200, out var maxEntries, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (maxDepth is < 1 or > 10)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'max_depth' must be between 1 and 10.");
        }

        if (maxEntries is < 1 or > 1000)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'max_entries' must be between 1 and 1000.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("path", out var path, out _);
        args.TryGetBool("recursive", false, out var recursive, out _);
        args.TryGetInt("max_depth", 4, out var maxDepth, out _);
        args.TryGetBool("include_ignored", false, out var includeIgnored, out _);
        args.TryGetInt("max_entries", 200, out var maxEntries, out _);

        var displayPath = string.IsNullOrWhiteSpace(path) ? "." : path.Trim();
        var resolver = new WorkspacePathResolver(context.WorkspaceRoot, context.AllowOutsideWorkspace);
        var start = resolver.Resolve(displayPath);

        if (!Directory.Exists(start))
        {
            return Task.FromResult(File.Exists(start)
                ? ToolResult.Fail("not_a_directory", $"'{displayPath}' is a file, not a directory.")
                : ToolResult.Fail("not_found", $"Directory '{displayPath}' was not found."));
        }

        var entries = new List<string>();
        var skipped = 0;
        var truncated = false;

        bool TryAdd(string line)
        {
            if (entries.Count >= maxEntries)
            {
                truncated = true;
                return false;
            }

            entries.Add(line);
            return true;
        }

        void Walk(string directory, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var childDirectories = WorkspaceEnumeration.EnumerateDirectories(directory, includeIgnored, ref skipped);
            var childFiles = WorkspaceEnumeration.EnumerateFiles(directory, ref skipped);

            foreach (var childDirectory in childDirectories)
            {
                var relative = resolver.ToRelativeOrAbsolute(childDirectory) + "/";
                if (!TryAdd(relative))
                {
                    return;
                }

                if (recursive && depth < maxDepth)
                {
                    Walk(childDirectory, depth + 1);
                    if (truncated)
                    {
                        return;
                    }
                }
            }

            foreach (var childFile in childFiles)
            {
                if (!TryAdd(resolver.ToRelativeOrAbsolute(childFile)))
                {
                    return;
                }
            }
        }

        Walk(start, 1);

        var builder = new StringBuilder();
        builder.Append("Listing of '").Append(displayPath).Append("' (recursive=")
            .Append(recursive ? "true" : "false")
            .Append(", max_depth=").Append(maxDepth)
            .Append(", include_ignored=").Append(includeIgnored ? "true" : "false")
            .Append("):");

        if (entries.Count == 0)
        {
            builder.Append("\n(no files or directories found)");
        }
        else
        {
            foreach (var entry in entries)
            {
                builder.Append('\n').Append(entry);
            }
        }

        if (truncated)
        {
            builder.Append("\n[truncated at ").Append(maxEntries).Append(" entries; narrow the path or raise max_entries]");
        }

        if (skipped > 0)
        {
            builder.Append("\n[skipped ").Append(skipped).Append(" item(s) that were unreadable or symbolic links]");
        }

        var content = TruncateToBudget(builder.ToString(), context.MaxOutputCharacters, out var budgetTruncated);
        var summary = $"{entries.Count} entr{(entries.Count == 1 ? "y" : "ies")}"
            + (truncated || budgetTruncated ? " (truncated)" : string.Empty);
        return Task.FromResult(ToolResult.Ok(content, summary));
    }

    private static string TruncateToBudget(string content, int maxCharacters, out bool truncated)
    {
        var limit = Math.Max(256, maxCharacters);
        if (content.Length <= limit)
        {
            truncated = false;
            return content;
        }

        truncated = true;
        return string.Concat(content.AsSpan(0, limit), "\n[output truncated to fit the tool output limit]");
    }
}
