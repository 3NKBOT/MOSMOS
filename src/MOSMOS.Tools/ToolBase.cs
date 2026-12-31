using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools;

/// <summary>
/// Shared plumbing for tools: parses argument JSON, validates it, and maps workspace/IO failures into structured
/// <see cref="ToolResult"/> values. Cancellation requested by the caller is always propagated.
/// </summary>
public abstract class ToolBase : ITool
{
    public abstract ToolDefinition Definition { get; }

    public ToolArgumentValidationResult ValidateArguments(string? argumentsJson)
    {
        var json = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return ToolArgumentValidationResult.Invalid($"Arguments must be valid JSON: {ex.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ToolArgumentValidationResult.Invalid("Arguments must be a single JSON object.");
            }

            return Validate(document.RootElement);
        }
    }

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        var validation = ValidateArguments(invocation.Call.ArgumentsJson);
        if (!validation.IsValid)
        {
            return ToolResult.Fail("invalid_arguments", validation.ErrorMessage ?? "The arguments are invalid.");
        }

        var json = string.IsNullOrWhiteSpace(invocation.Call.ArgumentsJson) ? "{}" : invocation.Call.ArgumentsJson;
        using var document = JsonDocument.Parse(json);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await ExecuteCoreAsync(document.RootElement, invocation.Context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (WorkspaceAccessException ex)
        {
            return ToolResult.Fail("access_denied", ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            return ToolResult.Fail("not_found", $"The path was not found: {ex.Message}");
        }
        catch (DirectoryNotFoundException ex)
        {
            return ToolResult.Fail("not_found", $"The path was not found: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return ToolResult.Fail("access_denied", $"Access was denied: {ex.Message}");
        }
        catch (IOException ex)
        {
            return ToolResult.Fail("io_error", $"The file system operation failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            return ToolResult.Fail("tool_error", $"The tool failed unexpectedly: {ex.Message}");
        }
    }

    /// <summary>Validates the root JSON object. Implementations must reject unknown properties and wrong types.</summary>
    protected abstract ToolArgumentValidationResult Validate(JsonElement arguments);

    protected abstract Task<ToolResult> ExecuteCoreAsync(
        JsonElement arguments,
        ToolExecutionContext context,
        CancellationToken cancellationToken);
}
