using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools;

/// <summary>
/// Lets the agent pause and ask the user a focused question mid-task, optionally with suggested choices. The run's
/// <see cref="ToolExecutionContext.UserQuestionHandler"/> shows the question in the UI and returns the answer, which
/// is sent back to the model as the tool result so it can continue.
/// </summary>
public sealed class AskUserTool : ToolBase
{
    public const int MaxQuestionLength = 2000;
    public const int MinOptions = 2;
    public const int MaxOptions = 6;
    public const int MaxOptionLength = 200;

    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "question", "options" };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "question": {
              "type": "string",
              "description": "One focused question for the user. Explain briefly why you need the answer when that is not obvious."
            },
            "options": {
              "type": "array",
              "items": { "type": "string" },
              "minItems": 2,
              "maxItems": 6,
              "description": "Optional short suggested answers shown as choices. Omit when the answer should be free-form; the user can always type their own answer."
            }
          },
          "required": ["question"],
          "additionalProperties": false
        }
        """;

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "ask_user",
        Description = "Ask the user a clarifying question and wait for their answer. Use when the request is ambiguous, when a decision between approaches is genuinely the user's to make, or when you need information only the user can provide. Provide concise options when there are a few clear choices; the user can also type a free-form answer. Ask one focused question at a time, do not ask trivial questions, and continue the task after receiving the answer.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return ToolArgumentValidationResult.Invalid("Arguments must be a single JSON object.");
        }

        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("question", out var question, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        var trimmedQuestion = question?.Trim() ?? string.Empty;
        if (trimmedQuestion.Length == 0)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'question' is required and must be a non-empty string.");
        }

        if (trimmedQuestion.Length > MaxQuestionLength)
        {
            return ToolArgumentValidationResult.Invalid($"Argument 'question' must be at most {MaxQuestionLength} characters.");
        }

        if (!TryReadOptions(arguments, out _, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(
        JsonElement arguments,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("question", out var question, out _);
        TryReadOptions(arguments, out var options, out _);
        var questionText = question!.Trim();

        if (context.UserQuestionHandler is null)
        {
            return ToolResult.Fail(
                "no_user_input",
                "No user is available to answer questions in this run. Continue with the best reasonable assumption, state any assumption clearly, and mention the open question in your final reply.");
        }

        AskUserAnswer answer;
        try
        {
            answer = await context.UserQuestionHandler(
                    new AskUserRequest { Question = questionText, Options = options },
                    cancellationToken)
                .ConfigureAwait(false)
                ?? AskUserAnswer.Skipped;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Fail("question_failed", $"The question could not be shown to the user: {ex.Message}");
        }

        if (!answer.Answered || string.IsNullOrWhiteSpace(answer.Text))
        {
            return ToolResult.Ok(
                "The user skipped the question without answering. Continue with your best judgment, state any assumption you make, and mention the unanswered question in your final reply.",
                "User skipped the question");
        }

        var answerText = answer.Text.Trim();
        return ToolResult.Ok(
            $"The user answered your question:\n{answerText}",
            "User answered: " + Collapse(answerText));
    }

    private static bool TryReadOptions(JsonElement arguments, out IReadOnlyList<string> options, out string? error)
    {
        options = [];
        error = null;
        if (!arguments.TryGetProperty("options", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            error = "Argument 'options' must be an array of strings.";
            return false;
        }

        var parsed = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = "Every item in 'options' must be a string.";
                return false;
            }

            var text = item.GetString()?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                error = "Items in 'options' must be non-empty strings.";
                return false;
            }

            if (text.Length > MaxOptionLength)
            {
                error = $"Each option must be at most {MaxOptionLength} characters.";
                return false;
            }

            if (parsed.Any(existing => string.Equals(existing, text, StringComparison.OrdinalIgnoreCase)))
            {
                error = "Items in 'options' must be unique.";
                return false;
            }

            parsed.Add(text);
        }

        if (parsed.Count == 1)
        {
            error = $"Argument 'options' must contain between {MinOptions} and {MaxOptions} choices when provided, or be omitted.";
            return false;
        }

        if (parsed.Count > MaxOptions)
        {
            error = $"Argument 'options' must contain between {MinOptions} and {MaxOptions} choices when provided, or be omitted.";
            return false;
        }

        options = parsed;
        return true;
    }

    private static string Collapse(string text)
    {
        var singleLine = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length <= 80 ? singleLine : singleLine[..80] + "…";
    }
}
