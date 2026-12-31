using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools.Editing;

/// <summary>Creates a new text file. Fails when the file already exists; never overwrites.</summary>
public sealed class CreateFileTool : EditingToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "path", "content" };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Path of the new file, relative to the workspace root or an absolute path, for example 'src/Calculator.cs' or 'C:/Users/me/notes.txt'. Parent directories are created as needed." },
            "content": { "type": "string", "description": "Complete initial text content of the file." }
          },
          "required": ["path", "content"],
          "additionalProperties": false
        }
        """;

    public CreateFileTool(WorkspaceEditingService service)
        : base(service)
    {
    }

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "create_file",
        Description = "Create a new text file (up to 1 MB, UTF-8). Fails with 'already_exists' when the file exists; use write_file or edit_file to change an existing file. Returns the applied change and a unified diff.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("path", out var path, out error)
            || !args.TryGetString("content", out var content, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'path' is required and must be a non-empty string.");
        }

        if (content is null)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'content' is required and must be a string.");
        }

        if (content.Contains('\0'))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'content' must not contain NUL characters.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("path", out var path, out _);
        args.TryGetString("content", out var content, out _);

        var result = await Service
            .CreateFileAsync(context.WorkspaceRoot, path!.Trim(), content ?? string.Empty, context.TaskId, cancellationToken, context.AllowOutsideWorkspace)
            .ConfigureAwait(false);
        return ToToolResult(result, context);
    }
}
