using System.Text.Json;
using System.Diagnostics;
using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

internal sealed record AutomaticVerificationResult(bool Skipped, bool Succeeded, string Report, int Calls);

/// <summary>Runs the existing, fixed-purpose .NET tools after an agent edit.</summary>
internal static class AutomaticProjectVerification
{
    public static async Task<AutomaticVerificationResult> RunAsync(
        IToolDispatcher dispatcher, IReadOnlyList<ToolDefinition> tools, ToolExecutionContext context,
        int iteration, ICollection<ToolInvocationRecord> records, IProgress<AgentEvent>? progress, CancellationToken token)
    {
        if (!tools.Any(tool => tool.Name == "build_project"))
            return new(true, false, "Automatic verification skipped because build_project is unavailable.", 0);

        var candidates = DotNetWorkspace.FindBuildTargets(context.WorkspaceRoot);
        if (candidates.Count != 1)
            return new(true, false, "Automatic verification skipped because the workspace has no unique .NET solution or project within two folders of the root. Select a build and test target explicitly.", 0);

        var target = candidates[0];
        var arguments = JsonSerializer.Serialize(new { target });
        var reports = new List<string>();
        var calls = 0;
        foreach (var name in new[] { "build_project", "run_tests" })
        {
            if (!tools.Any(tool => tool.Name == name)) continue;
            token.ThrowIfCancellationRequested();
            var call = new ToolCall("auto_" + Guid.NewGuid().ToString("N"), name, arguments);
            progress?.Report(new AgentEvent { Kind = AgentEventKind.ToolCallRequested, Iteration = iteration,
                ToolCallId = call.Id, ToolName = name, ToolArguments = arguments });
            progress?.Report(new AgentEvent { Kind = AgentEventKind.ToolExecutionStarted, Iteration = iteration,
                ToolCallId = call.Id, ToolName = name, ToolArguments = arguments });
            var timer = Stopwatch.StartNew();
            var callContext = context with
            {
                ReportOutputProgress = message => progress?.Report(new AgentEvent
                {
                    Kind = AgentEventKind.ToolOutput, Iteration = iteration,
                    ToolCallId = call.Id, ToolName = name, Text = message,
                }),
            };
            var result = await dispatcher.DispatchAsync(call, callContext, token).ConfigureAwait(false);
            timer.Stop();
            records.Add(new ToolInvocationRecord { ToolCallId = call.Id, ToolName = name, ArgumentsJson = arguments,
                Result = result, Elapsed = timer.Elapsed, Iteration = iteration });
            calls++;
            progress?.Report(new AgentEvent
            {
                Kind = result.Success ? AgentEventKind.ToolExecutionCompleted : AgentEventKind.ToolExecutionFailed,
                Iteration = iteration, ToolCallId = call.Id, ToolName = name, ToolArguments = arguments,
                ToolResult = result, Error = result.ErrorMessage, IsError = !result.Success,
            });
            var detail = result.Success
                ? name == "run_tests" ? result.Content : result.Summary
                : result.ErrorMessage ?? result.Content;
            if (detail.Length > 6000) detail = detail[..6000] + "\n[diagnostics truncated]";
            reports.Add($"{name} ({target}): {(result.Success ? "command succeeded" : "failed")}\n{detail}");
            if (!result.Success) return new(false, false, string.Join("\n", reports), calls);
        }
        return new(false, true, string.Join("\n", reports), calls);
    }
}
