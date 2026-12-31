using System.Text;
using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools.Editing;

/// <summary>Shared validation and result formatting for the file modification tools.</summary>
public abstract class EditingToolBase : ToolBase
{
    protected WorkspaceEditingService Service { get; }

    protected EditingToolBase(WorkspaceEditingService service)
    {
        Service = service ?? throw new ArgumentNullException(nameof(service));
    }

    protected static bool ValidateExpectedSha256(string? expectedSha256, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return true;
        }

        if (!FileHashes.IsValid(expectedSha256.Trim()))
        {
            error = "Argument 'expected_sha256' must be a 64-character hexadecimal SHA-256 hash.";
            return false;
        }

        return true;
    }

    protected static ToolArgumentValidationResult InvalidIfRequiredText(string? value, string name)
    {
        return value is null
            ? ToolArgumentValidationResult.Invalid($"Argument '{name}' is required and must be a string.")
            : value.Length == 0 && name is "path" or "old_text" or "search_text"
                ? ToolArgumentValidationResult.Invalid($"Argument '{name}' is required and must be a non-empty string.")
                : ToolArgumentValidationResult.Valid;
    }

    protected static ToolResult ToToolResult(FileEditResult result, ToolExecutionContext context)
    {
        if (!result.Success)
        {
            var message = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "The file operation failed." : result.ErrorMessage;
            return ToolResult.Fail(result.ErrorCode ?? "edit_failed", message);
        }

        var builder = new StringBuilder();
        builder.Append(string.IsNullOrWhiteSpace(result.Note) ? "File operation succeeded." : result.Note);
        if (result.Change is { } change)
        {
            builder.Append(" Operation: ").Append(change.Operation)
                .Append(". Status: ").Append(change.Status)
                .Append(". Change id: ").Append(change.Id).Append('.');
            if (!string.IsNullOrWhiteSpace(change.CheckpointId))
            {
                builder.Append(" Checkpoint: ").Append(change.CheckpointId).Append('.');
            }
        }

        if (!string.IsNullOrEmpty(result.Sha256))
        {
            builder.Append(" New SHA-256: ").Append(result.Sha256).Append('.');
        }

        builder.Append(" Lines changed: +").Append(result.LinesAdded).Append(" -").Append(result.LinesRemoved).Append('.');
        if (result.LineCount is { } lineCount)
        {
            builder.Append(" File lines: ").Append(lineCount).Append('.');
        }

        builder.Append('\n');
        if (!string.IsNullOrEmpty(result.UnifiedDiff))
        {
            var limit = Math.Max(512, context.MaxOutputCharacters);
            var remaining = limit - builder.Length;
            if (result.UnifiedDiff.Length <= remaining)
            {
                builder.Append(result.UnifiedDiff);
            }
            else
            {
                const string tail = "\n[diff truncated at the tool output limit; the complete diff is stored in the change journal]";
                var take = Math.Max(0, remaining - tail.Length);
                builder.Append(result.UnifiedDiff.AsSpan(0, Math.Min(take, result.UnifiedDiff.Length)));
                builder.Append(tail);
            }
        }

        return ToolResult.Ok(builder.ToString().TrimEnd(), result.Note ?? $"Updated {result.RelativePath}");
    }

    protected static string? ReadOptionalString(JsonElement arguments, string name)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString(name, out var value, out _);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
