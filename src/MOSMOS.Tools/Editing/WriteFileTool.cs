using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools.Editing;

/// <summary>Replaces the entire content of an existing workspace text file after a fresh read and conflict check.</summary>
public sealed class WriteFileTool : EditingToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "path", "content", "expected_sha256",
    };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Path of an existing file, relative to the workspace root or an absolute path." },
            "content": { "type": "string", "description": "Complete new text content of the file." },
            "expected_sha256": { "type": "string", "description": "Optional SHA-256 of the file content as last read. Required when read_file was not called in this task; a mismatch is reported as a conflict." }
          },
          "required": ["path", "content"],
          "additionalProperties": false
        }
        """;

    public WriteFileTool(WorkspaceEditingService service)
        : base(service)
    {
    }

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "write_file",
        Description = "Overwrite an existing text file with new content (up to 1 MB). Read the file with read_file first in the same task: the change is rejected with 'conflict' if the file changed on disk since it was read, and with 'unsaved_user_edits' if the editor has unsaved changes. Preserves encoding, BOM and line endings. Returns the applied change and a unified diff.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("path", out var path, out error)
            || !args.TryGetString("content", out var content, out error)
            || !args.TryGetString("expected_sha256", out var expectedSha, out error))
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

        return ValidateExpectedSha256(expectedSha, out error)
            ? ToolArgumentValidationResult.Valid
            : ToolArgumentValidationResult.Invalid(error!);
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("path", out var path, out _);
        args.TryGetString("content", out var content, out _);
        args.TryGetString("expected_sha256", out var expectedSha, out _);

        var result = await Service
            .WriteFileAsync(
                context.WorkspaceRoot,
                path!.Trim(),
                content ?? string.Empty,
                string.IsNullOrWhiteSpace(expectedSha) ? null : expectedSha.Trim(),
                context.TaskId,
                cancellationToken,
                context.AllowOutsideWorkspace)
            .ConfigureAwait(false);
        return ToToolResult(result, context);
    }
}
