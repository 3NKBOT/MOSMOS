using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Tests.Tools;

public sealed class AskUserToolTests
{
    private readonly AskUserTool _tool = new();

    [Fact]
    public void Definition_ExposesSnakeCaseNameAndStrictObjectSchema()
    {
        Assert.Equal("ask_user", _tool.Definition.Name);
        Assert.False(string.IsNullOrWhiteSpace(_tool.Definition.Description));
        using var schema = System.Text.Json.JsonDocument.Parse(_tool.Definition.ParametersSchemaJson);
        Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
        Assert.False(schema.RootElement.GetProperty("additionalProperties").GetBoolean());
    }

    [Theory]
    [InlineData("{}", "question")]
    [InlineData("""{"question":""}""", "question")]
    [InlineData("""{"question":"   "}""", "question")]
    [InlineData("""{"question":42}""", "question")]
    [InlineData("""{"question":"Pick one","extra":true}""", "Unknown argument")]
    [InlineData("""{"question":"Pick one","options":"a,b"}""", "array")]
    [InlineData("""{"question":"Pick one","options":["a",1]}""", "string")]
    [InlineData("""{"question":"Pick one","options":["a",""]}""", "non-empty")]
    [InlineData("""{"question":"Pick one","options":["a","A"]}""", "unique")]
    [InlineData("""{"question":"Pick one","options":["only"]}""", "between 2 and 6")]
    [InlineData("""{"question":"Pick one","options":["a","b","c","d","e","f","g"]}""", "between 2 and 6")]
    public void ValidateArguments_RejectsMalformedQuestionsAndOptions(string argumentsJson, string expectedFragment)
    {
        var validation = _tool.ValidateArguments(argumentsJson);

        Assert.False(validation.IsValid);
        Assert.Contains(expectedFragment, validation.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateArguments_AcceptsQuestionAloneAndQuestionWithOptions()
    {
        Assert.True(_tool.ValidateArguments("""{"question":"Which framework?"}""").IsValid);
        Assert.True(_tool.ValidateArguments("""{"question":"Which framework?","options":["WPF","Avalonia"]}""").IsValid);
        Assert.True(_tool.ValidateArguments("""{"question":"Which framework?","options":[]}""").IsValid);
    }

    [Fact]
    public void ValidateArguments_RejectsOverlongQuestionAndOption()
    {
        var longQuestion = new string('q', AskUserTool.MaxQuestionLength + 1);
        var longOption = new string('o', AskUserTool.MaxOptionLength + 1);

        Assert.False(_tool.ValidateArguments($$"""{"question":"{{longQuestion}}"}""").IsValid);
        Assert.False(_tool.ValidateArguments($$"""{"question":"Pick one","options":["{{longOption}}","b"]}""").IsValid);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsTheUsersAnswerAndPassesQuestionAndOptionsToTheHandler()
    {
        AskUserRequest? seen = null;
        var context = Context(async (request, _) =>
        {
            seen = request;
            await Task.Yield();
            return AskUserAnswer.FromUser("Avalonia");
        });

        var result = await _tool.ExecuteAsync(
            new ToolInvocation(new ToolCall("call-1", "ask_user", """{"question":" Which UI framework? ","options":["WPF","Avalonia"]}"""), context),
            CancellationToken.None);

        Assert.True(result.Success, result.Content);
        Assert.NotNull(seen);
        Assert.Equal("Which UI framework?", seen!.Question);
        Assert.Equal(["WPF", "Avalonia"], seen.Options.ToArray());
        Assert.Contains("The user answered your question:", result.Content, StringComparison.Ordinal);
        Assert.Contains("Avalonia", result.Content, StringComparison.Ordinal);
        Assert.Equal("User answered: Avalonia", result.Summary);
    }

    [Fact]
    public async Task ExecuteAsync_SkippedAnswer_TellsTheModelToContinueWithAssumptions()
    {
        var context = Context((_, _) => Task.FromResult(AskUserAnswer.Skipped));

        var result = await _tool.ExecuteAsync(
            new ToolInvocation(new ToolCall("call-1", "ask_user", """{"question":"Proceed?"}"""), context),
            CancellationToken.None);

        Assert.True(result.Success, result.Content);
        Assert.Contains("skipped", result.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("assumption", result.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("User skipped the question", result.Summary);
    }

    [Fact]
    public async Task ExecuteAsync_BlankAnsweredText_IsTreatedAsSkipped()
    {
        var context = Context((_, _) => Task.FromResult(AskUserAnswer.FromUser("   ")));

        var result = await _tool.ExecuteAsync(
            new ToolInvocation(new ToolCall("call-1", "ask_user", """{"question":"Proceed?"}"""), context),
            CancellationToken.None);

        Assert.True(result.Success, result.Content);
        Assert.Contains("skipped", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_NoHandler_FailsWithActionableGuidance()
    {
        var result = await _tool.ExecuteAsync(
            new ToolInvocation(new ToolCall("call-1", "ask_user", """{"question":"Proceed?"}"""), Context(null)),
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("no_user_input", result.ErrorCode);
        Assert.Contains("assumption", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_HandlerFailure_ReturnsStructuredError()
    {
        var context = Context((_, _) => throw new InvalidOperationException("dialog crashed"));

        var result = await _tool.ExecuteAsync(
            new ToolInvocation(new ToolCall("call-1", "ask_user", """{"question":"Proceed?"}"""), context),
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("question_failed", result.ErrorCode);
        Assert.Contains("dialog crashed", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var context = Context((_, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(AskUserAnswer.FromUser("never"));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await _tool.ExecuteAsync(
                new ToolInvocation(new ToolCall("call-1", "ask_user", """{"question":"Proceed?"}"""), context),
                cts.Token));
    }

    private static ToolExecutionContext Context(Func<AskUserRequest, CancellationToken, Task<AskUserAnswer>>? handler) => new()
    {
        WorkspaceRoot = Path.GetTempPath(),
        UserQuestionHandler = handler,
    };
}
