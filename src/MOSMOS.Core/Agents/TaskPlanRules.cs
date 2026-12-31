using System.Text.Json;

namespace MOSMOS.Core.Agents;

/// <summary>A single todo step tracked by the loop while the model works through update_task_plan.</summary>
public sealed record TaskPlanStep(string Text, string Status);

/// <summary>Shared rules for the update_task_plan tool and the execution loop's todo-list gate.</summary>
public static class TaskPlanRules
{
    public const int MinimumSteps = 2;
    public const int MaximumSteps = 12;
    public const int MaximumStepCharacters = 240;

    public static bool TryParseSteps(string? argumentsJson, out IReadOnlyList<TaskPlanStep> steps)
    {
        steps = [];
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("steps", out var array) ||
                array.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var parsed = new List<TaskPlanStep>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                parsed.Add(new TaskPlanStep(text.GetString()!.Trim(), status.GetString()!.Trim()));
            }

            steps = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>True when the steps describe a real todo list rather than the legacy one-step placeholder.</summary>
    public static bool IsRealPlan(IReadOnlyList<TaskPlanStep>? steps) => steps is { Count: >= MinimumSteps };

    public static bool IsFinished(IReadOnlyList<TaskPlanStep> steps) =>
        steps.Count > 0 && steps.All(step => step.Status == "completed");

    /// <summary>Returns null when the proposed todo list is valid, otherwise a corrective message for the model.</summary>
    public static string? Validate(IReadOnlyList<TaskPlanStep> proposed, IReadOnlyList<TaskPlanStep>? previous)
    {
        if (proposed.Count is < MinimumSteps or > MaximumSteps)
        {
            return $"Provide {MinimumSteps} to {MaximumSteps} concrete steps.";
        }

        foreach (var step in proposed)
        {
            if (string.IsNullOrWhiteSpace(step.Text) || step.Text.Length > MaximumStepCharacters)
            {
                return $"Every step needs text of 1 to {MaximumStepCharacters} characters.";
            }

            if (step.Status is not ("pending" or "in_progress" or "completed"))
            {
                return "Every step status must be pending, in_progress, or completed.";
            }
        }

        if (previous is { Count: > 0 })
        {
            var completed = previous
                .Where(step => step.Status == "completed")
                .Select(step => step.Text.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var step in proposed)
            {
                if (step.Status != "completed" && completed.Contains(step.Text))
                {
                    return $"Step '{step.Text}' was already completed and cannot be reopened. Keep it completed or give new work a different step text.";
                }
            }
        }

        var inProgressCount = proposed.Count(step => step.Status == "in_progress");
        if (inProgressCount > 1)
        {
            return "Only one step may be in_progress at a time. Work on one step at a time.";
        }

        if (IsFinished(proposed))
        {
            if (previous is null || !IsRealPlan(previous))
            {
                return "Start with the first step in_progress and the remaining steps pending; do not mark every step completed before doing the work.";
            }

            return null;
        }

        if (inProgressCount == 0)
        {
            return "Exactly one unfinished step must be in_progress; set the step you are working on to in_progress.";
        }

        return null;
    }
}
