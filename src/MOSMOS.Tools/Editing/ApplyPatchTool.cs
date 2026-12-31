using System.Text;
using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools.Editing;

/// <summary>
/// Applies several exact-text edits across one or more existing files in a single call. Edits run in order and the
/// first failure stops the patch, reporting exactly which edits were already applied and which were not attempted.
/// </summary>
public sealed class ApplyPatchTool : EditingToolBase
{
    private const int MaxEdits = 50;

    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "edits" };

    private static readonly HashSet<string> AllowedEditProperties = new(StringComparer.Ordinal)
    {
        "path", "old_text", "new_text", "replace_all", "expected_sha256",
    };

    public ApplyPatchTool(WorkspaceEditingService service)
        : base(service)
    {
    }

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "apply_patch",
        Description = "Apply several related exact-text edits across one or more existing files in a single call. Each edit uses the same rules as edit_file (old_text must occur exactly once unless replace_all is true). Edits run in order; the first failure stops the patch and reports which edits were applied and which were not attempted. Returns the applied diffs.",
        ParametersSchemaJson = """
        {
          "type": "object",
          "properties": {
            "edits": {
              "type": "array",
              "description": "Edits to apply in order (1-50).",
              "items": {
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
            }
          },
          "required": ["edits"],
          "additionalProperties": false
        }
        """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (!arguments.TryGetProperty("edits", out var edits) || edits.ValueKind != JsonValueKind.Array)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'edits' is required and must be an array of edit objects.");
        }

        var count = edits.GetArrayLength();
        if (count == 0)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'edits' must contain at least one edit.");
        }

        if (count > MaxEdits)
        {
            return ToolArgumentValidationResult.Invalid($"Argument 'edits' cannot contain more than {MaxEdits} edits in one call; split the patch into smaller batches.");
        }

        var index = 0;
        foreach (var edit in edits.EnumerateArray())
        {
            index++;
            if (edit.ValueKind != JsonValueKind.Object)
            {
                return ToolArgumentValidationResult.Invalid($"Edit #{index} must be a JSON object with path, old_text and new_text.");
            }

            var editArgs = new JsonArguments(edit);
            if (!editArgs.RejectUnknownProperties(AllowedEditProperties, out error)
                || !editArgs.TryGetString("path", out var path, out error)
                || !editArgs.TryGetString("old_text", out var oldText, out error)
                || !editArgs.TryGetString("new_text", out var newText, out error)
                || !editArgs.TryGetBool("replace_all", false, out _, out error)
                || !editArgs.TryGetString("expected_sha256", out var expectedSha, out error))
            {
                return ToolArgumentValidationResult.Invalid($"Edit #{index}: {error}");
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                return ToolArgumentValidationResult.Invalid($"Edit #{index}: argument 'path' is required and must be a non-empty string.");
            }

            if (string.IsNullOrEmpty(oldText))
            {
                return ToolArgumentValidationResult.Invalid($"Edit #{index}: argument 'old_text' is required and must be a non-empty string.");
            }

            if (newText is null)
            {
                return ToolArgumentValidationResult.Invalid($"Edit #{index}: argument 'new_text' is required and must be a string (it may be empty).");
            }

            if (oldText.Contains('\0') || newText.Contains('\0'))
            {
                return ToolArgumentValidationResult.Invalid($"Edit #{index}: 'old_text' and 'new_text' must not contain NUL characters.");
            }

            if (!ValidateExpectedSha256(expectedSha, out error))
            {
                return ToolArgumentValidationResult.Invalid($"Edit #{index}: {error}");
            }
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var edits = new List<PatchEdit>();
        foreach (var edit in arguments.GetProperty("edits").EnumerateArray())
        {
            var editArgs = new JsonArguments(edit);
            editArgs.TryGetString("path", out var path, out _);
            editArgs.TryGetString("old_text", out var oldText, out _);
            editArgs.TryGetString("new_text", out var newText, out _);
            editArgs.TryGetBool("replace_all", false, out var replaceAll, out _);
            editArgs.TryGetString("expected_sha256", out var expectedSha, out _);
            edits.Add(new PatchEdit(
                path!.Trim(),
                oldText ?? string.Empty,
                newText ?? string.Empty,
                replaceAll,
                string.IsNullOrWhiteSpace(expectedSha) ? null : expectedSha.Trim()));
        }

        // The registry evaluates only the first edit's path before approval; check every target path so rules
        // (deny rules and protected paths) cannot be bypassed by a later edit in the same patch.
        var policy = context.PermissionPolicy ?? ToolPermissionPolicy.Default;
        var resolver = new WorkspacePathResolver(context.WorkspaceRoot, context.AllowOutsideWorkspace);
        var askPaths = new List<string>();
        for (var index = 0; index < edits.Count; index++)
        {
            var fullPath = resolver.Resolve(edits[index].Path);
            var relativePath = resolver.ToRelativeOrAbsolute(fullPath);
            var permission = ToolPermissionEvaluator.Evaluate(policy, Definition.Name, relativePath, null, null);
            if (permission.Verdict == ToolPermissionVerdict.Deny)
            {
                var reason = permission.Reason ?? $"Permission denied for '{Definition.Name}' on '{relativePath}'.";
                return ToolResult.Fail(permission.Code, $"{reason} No edits were applied.");
            }

            // The registry already prompts for an Ask verdict on the first edit and only reaches this tool after
            // approval, so that first edit needs no second prompt; every later Ask edit still does.
            var registryApprovedFirstEdit = index == 0 && context.PermissionDecision?.Verdict == ToolPermissionVerdict.Ask;
            if (permission.Verdict == ToolPermissionVerdict.Ask && !registryApprovedFirstEdit)
            {
                askPaths.Add(relativePath);
            }
        }

        if (askPaths.Count > 0)
        {
            var request = new ToolApprovalRequest
            {
                ToolName = Definition.Name,
                Operation = "Apply edits to files",
                Path = askPaths[0],
                Details = $"Apply edits to file(s) requiring approval: {string.Join(", ", askPaths.Distinct(StringComparer.OrdinalIgnoreCase))}.",
            };
            ToolApprovalDecision decision;
            if (context.ApprovalHandler is null)
            {
                decision = ToolApprovalDecision.Deny("No approval handler is available, so this operation is denied by default.");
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
                return ToolResult.Fail("approval_denied", decision.Reason ?? "The patch was not approved by the user.");
            }
        }

        var applied = new List<string>();
        var appliedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < edits.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var edit = edits[index];
            var result = await Service
                .EditFileAsync(
                    context.WorkspaceRoot,
                    edit.Path,
                    edit.OldText,
                    edit.NewText,
                    edit.ReplaceAll,
                    edit.ExpectedSha256,
                    context.TaskId,
                    cancellationToken,
                    context.AllowOutsideWorkspace)
                .ConfigureAwait(false);
            if (!result.Success)
            {
                var code = result.ErrorCode ?? "edit_failed";
                var message = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "The edit failed." : result.ErrorMessage;
                var failure = new StringBuilder();
                failure.Append($"Edit #{index + 1} of {edits.Count} on '{edit.Path}' failed: {message}");
                if (applied.Count == 0)
                {
                    failure.Append("\nNo edits were applied.");
                }
                else
                {
                    failure.Append($"\n{applied.Count} earlier edit(s) were already applied and remain in place:");
                    foreach (var appliedContent in applied)
                    {
                        failure.Append("\n\n").Append(appliedContent);
                    }
                }

                var remaining = edits.Count - index - 1;
                if (remaining > 0)
                {
                    failure.Append($"\n{remaining} later edit(s) were not attempted because the patch stopped at the first failure.");
                }

                return ToolResult.Fail(code, failure.ToString());
            }

            appliedFiles.Add(result.RelativePath ?? edit.Path);
            var formatted = ToToolResult(result, context);
            applied.Add($"--- Edit #{index + 1}: {result.RelativePath ?? edit.Path} ---\n{formatted.Content}");
        }

        var summary = $"Applied {edits.Count} edit(s) across {appliedFiles.Count} file(s): {string.Join(", ", appliedFiles)}.";
        var builder = new StringBuilder();
        builder.AppendLine(summary);
        var body = string.Join("\n\n", applied);
        var limit = Math.Max(512, context.MaxOutputCharacters);
        if (body.Length > limit)
        {
            const string tail = "\n[remaining diffs truncated at the tool output limit; every edit was applied and stored in the change journal]";
            var take = Math.Max(0, limit - tail.Length);
            builder.Append(body.AsSpan(0, Math.Min(take, body.Length)));
            builder.Append(tail);
        }
        else
        {
            builder.Append(body);
        }

        return ToolResult.Ok(builder.ToString().TrimEnd(), summary);
    }

    private sealed record PatchEdit(string Path, string OldText, string NewText, bool ReplaceAll, string? ExpectedSha256);
}
