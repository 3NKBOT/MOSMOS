using System.Globalization;
using System.Text;
using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools;

/// <summary>Returns metadata for a workspace file or directory. Read-only.</summary>
public sealed class GetFileInfoTool : ToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "path" };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "File or directory to inspect, relative to the workspace root or an absolute path." }
          },
          "required": ["path"],
          "additionalProperties": false
        }
        """;

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "get_file_info",
        Description = "Get metadata for a file or directory: type, size, timestamps, attributes, and (for text files) line count.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("path", out var path, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        return string.IsNullOrWhiteSpace(path)
            ? ToolArgumentValidationResult.Invalid("Argument 'path' is required and must be a non-empty string.")
            : ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("path", out var path, out _);
        var displayPath = path!.Trim();

        var resolver = new WorkspacePathResolver(context.WorkspaceRoot, context.AllowOutsideWorkspace);
        var resolved = resolver.Resolve(displayPath);

        if (!File.Exists(resolved) && !Directory.Exists(resolved))
        {
            return ToolResult.Fail("not_found", $"Path '{displayPath}' was not found.");
        }

        var relative = resolver.ToRelativeOrAbsolute(resolved);
        if (relative.Length == 0)
        {
            relative = ".";
        }

        var attributes = File.GetAttributes(resolved);
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        var builder = new StringBuilder();
        builder.Append("path: ").Append(relative)
            .Append("\ntype: ").Append(isDirectory ? "directory" : "file")
            .Append("\ncreated_utc: ").Append(File.GetCreationTimeUtc(resolved).ToString("O", CultureInfo.InvariantCulture))
            .Append("\nmodified_utc: ").Append(File.GetLastWriteTimeUtc(resolved).ToString("O", CultureInfo.InvariantCulture))
            .Append("\nattributes: ").Append(attributes);

        string summary;
        if (isDirectory)
        {
            builder.Append("\ncontents: use list_files or get_project_structure to inspect this directory");
            summary = $"directory '{relative}'";
        }
        else
        {
            var info = new FileInfo(resolved);
            builder.Append("\nsize_bytes: ").Append(info.Length)
                .Append("\nextension: ").Append(string.IsNullOrEmpty(info.Extension) ? "(none)" : info.Extension);

            if (info.Length > WorkspaceEnumeration.MaximumTextFileBytes)
            {
                builder.Append("\nline_count: not counted (larger than 1 MB)");
            }
            else
            {
                try
                {
                    if (await WorkspaceEnumeration.IsBinaryAsync(resolved, cancellationToken).ConfigureAwait(false))
                    {
                        builder.Append("\nline_count: not counted (binary file)");
                    }
                    else
                    {
                        var lines = await File.ReadAllLinesAsync(resolved, cancellationToken).ConfigureAwait(false);
                        builder.Append("\nline_count: ").Append(lines.Length);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    builder.Append("\nline_count: unavailable (").Append(ex.Message).Append(')');
                }
            }

            summary = $"file '{relative}', {info.Length} bytes";
        }

        var content = builder.ToString();
        var limit = Math.Max(256, context.MaxOutputCharacters);
        if (content.Length > limit)
        {
            content = string.Concat(content.AsSpan(0, limit), "\n[output truncated to fit the tool output limit]");
        }

        return ToolResult.Ok(content, summary);
    }
}
