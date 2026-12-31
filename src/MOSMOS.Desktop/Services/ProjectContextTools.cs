using System.Text.Json;
using MOSMOS.Context;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Desktop.Services;

public sealed class UpdateTaskPlanTool(ProjectContextService project) : ToolBase
{
    public override ToolDefinition Definition { get; } = new()
    {
        Name = "update_task_plan",
        Description = "Save the task todo list. Send the complete list of 2 to 12 concrete steps with status pending, in_progress or completed. Start with exactly one step in_progress and work on it before starting the next. Never mark a step completed until its work is done.",
        ParametersSchemaJson = """
            {"type":"object","properties":{"steps":{"type":"array","minItems":2,"maxItems":12,
            "items":{"type":"object","properties":{"text":{"type":"string","maxLength":240},"status":{"type":"string","enum":["pending","in_progress","completed"]}},
            "required":["text","status"],"additionalProperties":false}}},"required":["steps"],"additionalProperties":false}
            """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        if (arguments.EnumerateObject().Any(p => p.Name != "steps") ||
            !arguments.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array ||
            steps.GetArrayLength() is < TaskPlanRules.MinimumSteps or > TaskPlanRules.MaximumSteps)
            return ToolArgumentValidationResult.Invalid($"Provide {TaskPlanRules.MinimumSteps} to {TaskPlanRules.MaximumSteps} steps.");
        foreach (var step in steps.EnumerateArray())
        {
            if (step.ValueKind != JsonValueKind.Object || step.EnumerateObject().Any(p => p.Name is not ("text" or "status")) ||
                !step.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(text.GetString()) || text.GetString()!.Length > TaskPlanRules.MaximumStepCharacters ||
                !step.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String ||
                status.GetString() is not ("pending" or "in_progress" or "completed"))
                return ToolArgumentValidationResult.Invalid("Each step needs text and a valid status.");
        }
        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.SessionId)) return ToolResult.Fail("no_session", "No conversation is active.");
        var steps = arguments.GetProperty("steps").EnumerateArray()
            .Select(step => new PlanStep(step.GetProperty("text").GetString()!.Trim(), step.GetProperty("status").GetString()!)).ToArray();
        var current = await project.GetPlanOrNullAsync(context.WorkspaceRoot, context.SessionId, cancellationToken).ConfigureAwait(false);
        var proposed = steps.Select(step => new TaskPlanStep(step.Text, step.Status)).ToArray();
        var previous = current?.Steps.Select(step => new TaskPlanStep(step.Text, step.Status)).ToArray();
        var error = TaskPlanRules.Validate(proposed, previous);
        if (error is not null) return ToolResult.Fail("invalid_task_plan", error);
        var plan = await project.UpdateStepsAsync(context.WorkspaceRoot, context.SessionId, steps, cancellationToken).ConfigureAwait(false);
        return ToolResult.Ok(ProjectContextService.Format(plan), "Task checklist saved.");
    }
}

public sealed class RememberProjectFactTool(ProjectContextService project) : ToolBase
{
    public override ToolDefinition Definition { get; } = new()
    {
        Name = "remember_project_fact",
        Description = "Remember a durable project convention or decision for future tasks. Do not save secrets or transient guesses.",
        ParametersSchemaJson = """
            {"type":"object","properties":{"key":{"type":"string"},"content":{"type":"string"}},
            "required":["key","content"],"additionalProperties":false}
            """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        if (arguments.EnumerateObject().Any(p => p.Name is not ("key" or "content")) ||
            !arguments.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String ||
            !arguments.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(key.GetString()) || key.GetString()!.Length > 120 ||
            string.IsNullOrWhiteSpace(content.GetString()) || content.GetString()!.Length > 1500)
            return ToolArgumentValidationResult.Invalid("Provide a key of up to 120 characters and content of up to 1500 characters.");
        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var entry = await project.RememberAsync(context.WorkspaceRoot, arguments.GetProperty("key").GetString()!,
            arguments.GetProperty("content").GetString()!, cancellationToken).ConfigureAwait(false);
        return ToolResult.Ok($"Saved project note: {entry.Key}", "Project note saved.");
    }
}
