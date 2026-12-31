namespace MOSMOS.Models;

/// <summary>
/// A question the agent pauses to ask the user mid-task (the ask_user tool). The agent loop forwards these requests
/// to the UI through <see cref="ToolExecutionContext.UserQuestionHandler"/>.
/// </summary>
public sealed record AskUserRequest
{
    public required string Question { get; init; }

    /// <summary>Optional suggested answers shown as choices; the user can still type a free-form answer.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];
}

/// <summary>The user's reply to an <see cref="AskUserRequest"/>; skipped means no answer was provided.</summary>
public sealed record AskUserAnswer(string Text, bool Answered)
{
    public static AskUserAnswer Skipped { get; } = new(string.Empty, false);

    public static AskUserAnswer FromUser(string text) => new(text, true);
}
