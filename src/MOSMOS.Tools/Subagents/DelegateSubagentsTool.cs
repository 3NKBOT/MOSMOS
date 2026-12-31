using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Tools.Subagents;

public interface IConditionalTool
{
    bool IsEnabled { get; }
}

public sealed class DelegateSubagentsTool(
    IServiceProvider services, IChatService chat, ISettingsService settings, ILoggerFactory loggers) : ToolBase, IConditionalTool
{
    public bool IsEnabled => settings.Current.SubagentsEnabled;

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "delegate_subagents",
        Description = "Delegate independent read-only code exploration or review. Each assignment uses a separate context and returns a concise summary.",
        ParametersSchemaJson = """
            {"type":"object","properties":{"assignments":{"type":"array","minItems":1,"maxItems":3,
            "items":{"type":"object","properties":{"role":{"type":"string","enum":["explorer","reviewer"]},
            "task":{"type":"string"}},"required":["role","task"],"additionalProperties":false}}},
            "required":["assignments"],"additionalProperties":false}
            """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        if (arguments.EnumerateObject().Any(p => p.Name != "assignments") ||
            !arguments.TryGetProperty("assignments", out var assignments) || assignments.ValueKind != JsonValueKind.Array ||
            assignments.GetArrayLength() is < 1 or > 3)
            return ToolArgumentValidationResult.Invalid("Provide one to three assignments.");
        foreach (var item in assignments.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Any(p => p.Name is not ("role" or "task")) ||
                !item.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String ||
                role.GetString() is not ("explorer" or "reviewer") ||
                !item.TryGetProperty("task", out var task) || task.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(task.GetString()) || task.GetString()!.Length > 3000)
                return ToolArgumentValidationResult.Invalid("Each assignment needs an explorer or reviewer role and a task of up to 3000 characters.");
        }
        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (!IsEnabled) return ToolResult.Fail("disabled", "Subagents are disabled in Settings.");
        if (string.IsNullOrWhiteSpace(context.ProviderId) || string.IsNullOrWhiteSpace(context.ModelId))
            return ToolResult.Fail("no_model", "A parent model is required for subagents.");
        var assignments = arguments.GetProperty("assignments").EnumerateArray()
            .Select(a => new SubagentAssignment(a.GetProperty("role").GetString()!, a.GetProperty("task").GetString()!)).ToArray();
        // Resolve the dispatcher at execution time so tool registration does not depend on itself.
        var coordinator = new ReadOnlySubagentCoordinator(chat, services.GetRequiredService<IToolDispatcher>(), loggers);
        var outcomes = await coordinator.RunAsync(assignments, context, settings.Current.SubagentConcurrency, cancellationToken)
            .ConfigureAwait(false);
        var text = string.Join("\n\n", outcomes.Select((outcome, i) =>
            $"{outcome.Role} {i + 1} ({(outcome.Succeeded ? "completed" : "failed")}):\n{outcome.Summary}"));
        return ToolResult.Ok(text, $"{outcomes.Count(o => o.Succeeded)}/{outcomes.Count} subagents completed.");
    }
}
