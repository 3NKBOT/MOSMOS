namespace MOSMOS.Models;

/// <summary>
/// Result of validating a tool call before dispatch. A rejected call is reported to the model instead of being run.
/// </summary>
public sealed record ToolCallValidation(bool IsValid, string? ErrorCode = null, string? ErrorMessage = null)
{
    public static ToolCallValidation Valid { get; } = new(true);

    public static ToolCallValidation Invalid(string errorCode, string errorMessage) => new(false, errorCode, errorMessage);
}
