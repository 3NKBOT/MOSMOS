namespace MOSMOS.Models;

/// <summary>
/// Structured outcome of a tool call. Tool failures (unknown tool, invalid arguments, denied paths, I/O errors) are
/// represented as unsuccessful results so they can be returned to the model for correction; they do not throw.
/// </summary>
public sealed record ToolResult
{
    public bool Success { get; init; }

    /// <summary>Content sent back to the model for a successful call; for failures it is a readable error description.</summary>
    public string Content { get; init; } = string.Empty;

    /// <summary>Short machine-readable failure category, for example <c>invalid_arguments</c> or <c>access_denied</c>.</summary>
    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    /// <summary>Optional suggestion for the model on how to fix the error.</summary>
    public string? SuggestedFix { get; init; }

    /// <summary>One-line description of the result for the UI timeline.</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>
    /// Images produced by a successful tool call (for example a screenshot). The agent loop forwards them to the model
    /// as a follow-up user message because tool-result messages cannot carry images on every provider protocol.
    /// </summary>
    public IReadOnlyList<ImageAttachment>? Images { get; init; }

    /// <summary>Optional structured key-value metadata attached by the tool (for example line counts, exit codes, or timings).</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    public static ToolResult Ok(
        string content,
        string? summary = null,
        IReadOnlyList<ImageAttachment>? images = null,
        IReadOnlyDictionary<string, string>? metadata = null) => new()
    {
        Success = true,
        Content = content,
        Summary = string.IsNullOrWhiteSpace(summary) ? FirstLine(content) : summary,
        Images = images is { Count: > 0 } ? images : null,
        Metadata = metadata is { Count: > 0 } ? metadata : null,
    };

    public static ToolResult Fail(
        string errorCode,
        string errorMessage,
        string? suggestedFix = null,
        IReadOnlyDictionary<string, string>? metadata = null) => new()
    {
        Success = false,
        ErrorCode = errorCode,
        ErrorMessage = errorMessage,
        SuggestedFix = suggestedFix,
        Content = suggestedFix != null 
            ? $"Error ({errorCode}): {errorMessage}\nSuggested fix: {suggestedFix}" 
            : $"Error ({errorCode}): {errorMessage}",
        Summary = errorMessage,
        Metadata = metadata is { Count: > 0 } ? metadata : null,
    };

    private static string FirstLine(string content)
    {
        var lineEnd = content.IndexOfAny(['\r', '\n']);
        var line = lineEnd < 0 ? content : content[..lineEnd];
        return line.Length <= 120 ? line : line[..120] + "…";
    }
}
