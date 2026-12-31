using System.Text;
using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools;

/// <summary>Returns an indented tree of the workspace (bounded by depth and entries). Read-only.</summary>
public sealed class GetProjectStructureTool : ToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "path", "max_depth", "max_entries", "include_ignored",
    };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Directory to describe, relative to the workspace root or an absolute path. Defaults to '.'." },
            "max_depth": { "type": "integer", "minimum": 1, "maximum": 8, "description": "Maximum directory depth to show below the starting directory. Defaults to 3." },
            "max_entries": { "type": "integer", "minimum": 1, "maximum": 1000, "description": "Maximum number of tree entries to return. Defaults to 300." },
            "include_ignored": { "type": "boolean", "description": "Include folders that are skipped by default (.git, node_modules, bin, obj, dist, build, target, vendor, packages and similar). Defaults to false." }
          },
          "additionalProperties": false
        }
        """;

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "get_project_structure",
        Description = "Get an indented overview tree of a workspace directory, skipping common build/dependency folders by default. Use it first to orient yourself, then list_files/read_file/search_files for detail.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("path", out _, out error)
            || !args.TryGetInt("max_depth", 3, out var maxDepth, out error)
            || !args.TryGetInt("max_entries", 300, out var maxEntries, out error)
            || !args.TryGetBool("include_ignored", false, out _, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (maxDepth is < 1 or > 8)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'max_depth' must be between 1 and 8.");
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
        args.TryGetInt("max_depth", 3, out var maxDepth, out _);
        args.TryGetInt("max_entries", 300, out var maxEntries, out _);
        args.TryGetBool("include_ignored", false, out var includeIgnored, out _);

        var displayPath = string.IsNullOrWhiteSpace(path) ? "." : path.Trim();
        var resolver = new WorkspacePathResolver(context.WorkspaceRoot, context.AllowOutsideWorkspace);
        var start = resolver.Resolve(displayPath);

        if (!Directory.Exists(start))
        {
            return Task.FromResult(File.Exists(start)
                ? ToolResult.Fail("not_a_directory", $"'{displayPath}' is a file, not a directory.")
                : ToolResult.Fail("not_found", $"Directory '{displayPath}' was not found."));
        }

        var lines = new List<string>();
        var directories = 0;
        var files = 0;
        var skipped = 0;
        var truncated = false;

        bool TryAdd(string line)
        {
            if (lines.Count >= maxEntries)
            {
                truncated = true;
                return false;
            }

            lines.Add(line);
            return true;
        }

        void Walk(string directory, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var indent = new string(' ', depth * 2);
            var childDirectories = WorkspaceEnumeration.EnumerateDirectories(directory, includeIgnored, ref skipped);
            var childFiles = WorkspaceEnumeration.EnumerateFiles(directory, ref skipped);

            foreach (var childDirectory in childDirectories)
            {
                if (!TryAdd(indent + Path.GetFileName(childDirectory) + "/"))
                {
                    return;
                }

                directories++;
                if (depth + 1 < maxDepth)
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
                if (!TryAdd(indent + Path.GetFileName(childFile)))
                {
                    return;
                }

                files++;
            }
        }

        Walk(start, 0);

        var builder = new StringBuilder();
        builder.Append("Project structure of '").Append(displayPath).Append("' (max_depth=").Append(maxDepth)
            .Append(", include_ignored=").Append(includeIgnored ? "true" : "false").Append("):");

        if (lines.Count == 0)
        {
            builder.Append("\n(empty directory)");
        }
        else
        {
            foreach (var line in lines)
            {
                builder.Append('\n').Append(line);
            }
        }

        if (truncated)
        {
            builder.Append("\n[truncated at ").Append(maxEntries).Append(" entries; narrow the path or raise max_depth/max_entries]");
        }

        if (skipped > 0)
        {
            builder.Append("\n[skipped ").Append(skipped).Append(" item(s) that were unreadable or symbolic links]");
        }

        var limit = Math.Max(256, context.MaxOutputCharacters);
        var content = builder.ToString();
        var budgetTruncated = false;
        if (content.Length > limit)
        {
            budgetTruncated = true;
            content = string.Concat(content.AsSpan(0, limit), "\n[output truncated to fit the tool output limit]");
        }

        var summary = $"{directories} director{(directories == 1 ? "y" : "ies")}, {files} file(s)"
            + (truncated || budgetTruncated ? " (truncated)" : string.Empty);
        return Task.FromResult(ToolResult.Ok(content, summary));
    }
}
