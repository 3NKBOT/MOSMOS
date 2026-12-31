using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools.Editing;

/// <summary>Replaces every occurrence of search_text with replacement in an existing text file.</summary>
public sealed class ReplaceTextTool : EditingToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "path", "search_text", "replacement", "expected_sha256",
    };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Path of an existing file, relative to the workspace root or an absolute path." },
            "search_text": { "type": "string", "description": "Exact text to search for. Every occurrence is replaced." },
            "replacement": { "type": "string", "description": "Text that replaces each occurrence. Use an empty string to remove it." },
            "expected_sha256": { "type": "string", "description": "Optional SHA-256 of the file content as last read; a mismatch is reported as a conflict." }
          },
          "required": ["path", "search_text", "replacement"],
          "additionalProperties": false
        }
        """;

    public ReplaceTextTool(WorkspaceEditingService service)
        : base(service)
    {
    }

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "replace_text",
        Description = "Replace all exact occurrences of search_text with replacement in an existing text file. Read the file with read_file first in the same task. Fails with 'text_not_found' when nothing matches. Preserves encoding, BOM and line endings. Returns the applied change and a unified diff.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("path", out var path, out error)
            || !args.TryGetString("search_text", out var searchText, out error)
            || !args.TryGetString("replacement", out var replacement, out error)
            || !args.TryGetString("expected_sha256", out var expectedSha, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'path' is required and must be a non-empty string.");
        }

        if (string.IsNullOrEmpty(searchText))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'search_text' is required and must be a non-empty string.");
        }

        if (replacement is null)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'replacement' is required and must be a string (it may be empty).");
        }

        if (searchText.Contains('\0') || replacement.Contains('\0'))
        {
            return ToolArgumentValidationResult.Invalid("Arguments 'search_text' and 'replacement' must not contain NUL characters.");
        }

        return ValidateExpectedSha256(expectedSha, out error)
            ? ToolArgumentValidationResult.Valid
            : ToolArgumentValidationResult.Invalid(error!);
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("path", out var path, out _);
        args.TryGetString("search_text", out var searchText, out _);
        args.TryGetString("replacement", out var replacement, out _);
        args.TryGetString("expected_sha256", out var expectedSha, out _);

        var result = await Service
            .ReplaceTextAsync(
                context.WorkspaceRoot,
                path!.Trim(),
                searchText ?? string.Empty,
                replacement ?? string.Empty,
                string.IsNullOrWhiteSpace(expectedSha) ? null : expectedSha.Trim(),
                context.TaskId,
                cancellationToken,
                context.AllowOutsideWorkspace)
            .ConfigureAwait(false);
        return ToToolResult(result, context);
    }
}
