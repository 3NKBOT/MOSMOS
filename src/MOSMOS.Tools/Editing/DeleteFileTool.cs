using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools.Editing;

/// <summary>
/// Deletes a single file from the workspace. Deletion is destructive: it is denied unless the execution context
/// supplies an approval handler and the user explicitly approves. Denied attempts are recorded as Rejected.
/// </summary>
public sealed class DeleteFileTool : EditingToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "path" };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Path of the file to delete, relative to the workspace root or an absolute path." }
          },
          "required": ["path"],
          "additionalProperties": false
        }
        """;

    public DeleteFileTool(WorkspaceEditingService service)
        : base(service)
    {
    }

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "delete_file",
        Description = "Delete a single file from the workspace. This is destructive and requires explicit user approval: without an approval prompt or when the user declines, the file is left untouched and the attempt is recorded as rejected. The original content is backed up so the deletion can be rolled back. Returns the applied change and a unified diff.",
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

        // Resolve for the approval prompt without modifying anything.
        string relative;
        string fullPath;
        try
        {
            var resolver = new WorkspacePathResolver(context.WorkspaceRoot, context.AllowOutsideWorkspace);
            fullPath = resolver.Resolve(displayPath);
            relative = resolver.ToRelativeOrAbsolute(fullPath);
        }
        catch (WorkspaceAccessException ex)
        {
            return ToolResult.Fail("access_denied", ex.Message);
        }

        if (Directory.Exists(fullPath))
        {
            return ToolResult.Fail("is_directory", $"'{relative}' is a directory; delete_file only removes single files.");
        }

        if (!File.Exists(fullPath))
        {
            return ToolResult.Fail("not_found", $"File '{relative}' was not found.");
        }

        var size = new FileInfo(fullPath).Length;
        var request = new ToolApprovalRequest
        {
            ToolName = Definition.Name,
            Operation = "Delete file",
            Path = relative,
            Details = $"Delete '{relative}' ({size} bytes) from the workspace. The original content is backed up in the change journal and the deletion can be rolled back.",
        };

        ToolApprovalDecision decision;
        if (context.PermissionDecision?.Verdict == ToolPermissionVerdict.Allow)
        {
            decision = ToolApprovalDecision.Allow;
        }
        else if (context.ApprovalHandler is null)
        {
            decision = ToolApprovalDecision.Deny("No approval handler is available, so destructive operations are denied by default.");
        }
        else
        {
            try
            {
                decision = await context.ApprovalHandler(request, cancellationToken).ConfigureAwait(false)
                    ?? ToolApprovalDecision.Deny("The approval handler returned no decision.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                decision = ToolApprovalDecision.Deny($"The approval request failed: {ex.Message}");
            }
        }

        if (!decision.Approved)
        {
            var rejected = await Service
                .RecordRejectedDeleteAsync(context.WorkspaceRoot, displayPath, context.TaskId, decision.Reason, cancellationToken, context.AllowOutsideWorkspace)
                .ConfigureAwait(false);
            return ToToolResult(rejected, context);
        }

        var result = await Service
            .DeleteFileAsync(context.WorkspaceRoot, displayPath, context.TaskId, cancellationToken, context.AllowOutsideWorkspace)
            .ConfigureAwait(false);
        return ToToolResult(result, context);
    }
}
