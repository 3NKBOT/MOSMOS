using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools.Editing;

/// <summary>Replaces one exact, unique occurrence (or all occurrences when replace_all is true) of old_text with new_text.</summary>
public sealed class EditFileTool : EditingToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "path", "old_text", "new_text", "replace_all", "expected_sha256",
    };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Path of an existing file, relative to the workspace root or an absolute path." },
            "old_text": { "type": "string", "description": "Exact text to find, including indentation and line breaks. It must match exactly once unless replace_all is true." },
            "new_text": { "type": "string", "description": "Replacement text. Use an empty string to remove the matched text." },
            "replace_all": { "type": "boolean", "description": "Replace every occurrence of old_text instead of requiring a unique match. Defaults to false." },
            "expected_sha256": { "type": "string", "description": "Optional SHA-256 of the file content as last read; a mismatch is reported as a conflict." }
          },
          "required": ["path", "old_text", "new_text"],
          "additionalProperties": false
        }
        """;

    public EditFileTool(WorkspaceEditingService service)
        : base(service)
    {
    }

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "edit_file",
        Description = "Make a focused edit to an existing text file by replacing exact text. Read the file with read_file first in the same task. old_text must occur exactly once unless replace_all is true; otherwise the edit is rejected ('text_not_found' or 'text_not_unique'). Preserves encoding, BOM and line endings. Returns the applied change and a unified diff.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("path", out var path, out error)
            || !args.TryGetString("old_text", out var oldText, out error)
            || !args.TryGetString("new_text", out var newText, out error)
            || !args.TryGetBool("replace_all", false, out _, out error)
            || !args.TryGetString("expected_sha256", out var expectedSha, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'path' is required and must be a non-empty string.");
        }

        if (string.IsNullOrEmpty(oldText))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'old_text' is required and must be a non-empty string.");
        }

        if (newText is null)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'new_text' is required and must be a string (it may be empty).");
        }

        if (oldText.Contains('\0') || newText.Contains('\0'))
        {
            return ToolArgumentValidationResult.Invalid("Arguments 'old_text' and 'new_text' must not contain NUL characters.");
        }

        return ValidateExpectedSha256(expectedSha, out error)
            ? ToolArgumentValidationResult.Valid
            : ToolArgumentValidationResult.Invalid(error!);
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("path", out var path, out _);
        args.TryGetString("old_text", out var oldText, out _);
        args.TryGetString("new_text", out var newText, out _);
        args.TryGetBool("replace_all", false, out var replaceAll, out _);
        args.TryGetString("expected_sha256", out var expectedSha, out _);

        var result = await Service
            .EditFileAsync(
                context.WorkspaceRoot,
                path!.Trim(),
                oldText ?? string.Empty,
                newText ?? string.Empty,
                replaceAll,
                string.IsNullOrWhiteSpace(expectedSha) ? null : expectedSha.Trim(),
                context.TaskId,
                cancellationToken,
                context.AllowOutsideWorkspace)
            .ConfigureAwait(false);
        return ToToolResult(result, context);
    }
}
