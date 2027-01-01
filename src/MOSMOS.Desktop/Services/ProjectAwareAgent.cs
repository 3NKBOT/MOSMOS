using System.IO;
using MOSMOS.Context;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Mcp;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Desktop.Services;

public sealed class ProjectAwareAgent(
    AgentOrchestrator inner,
    ProjectContextService project,
    WorkspaceInstructionsService instructions,
    McpToolDispatcher mcpTools,
    ISettingsService settings,
    ILogger<ProjectAwareAgent> logger) : IAgent
{
    public async Task<AgentRunResult> RunAsync(AgentTask task, AgentExecutionContext context,
        IProgress<AgentEvent>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await mcpTools.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.LogWarning(ex, "MCP tools could not be refreshed."); }

        // General chats are not attached to a project: never scan the scratch folder for instructions, notes,
        // repository maps, or code references, because that makes the model assume a project exists.
        if (!context.GeneralChat && Directory.Exists(context.WorkspaceRoot))
        {
            try
            {
                var loaded = await instructions.LoadAsync(context.WorkspaceRoot, cancellationToken).ConfigureAwait(false);
                if (loaded.HasInstructions)
                {
                    task = task with { RepositoryInstructions = WorkspaceInstructionsService.Format(loaded) };
                    logger.LogInformation(
                        "Loaded {Count} repository instruction file(s) from {WorkspaceRoot}; skipped {Skipped}.",
                        loaded.Files.Count,
                        context.WorkspaceRoot,
                        loaded.Skipped.Count);
                }

                if (loaded.Skipped.Count > 0)
                {
                    logger.LogWarning(
                        "Skipped repository instruction file(s): {Skipped}",
                        string.Join("; ", loaded.Skipped));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning(ex, "Repository instructions could not be loaded."); }
        }

        var sessionId = context.SessionId;
        if (string.IsNullOrWhiteSpace(sessionId) || !Directory.Exists(context.WorkspaceRoot))
            return await inner.RunAsync(task, context, progress, cancellationToken).ConfigureAwait(false);

        ProjectTaskPlan? plan = null;
        try
        {
            plan = await project.StartAsync(context.WorkspaceRoot, sessionId, task.UserRequest, cancellationToken)
                .ConfigureAwait(false);
            if (plan.Steps.Count > 0)
            {
                progress?.Report(new AgentEvent { Kind = AgentEventKind.ProjectPlanUpdated, Text = ProjectContextService.Format(plan) });
            }
            if (!context.GeneralChat)
            {
                var reference = await project.BuildReferenceResultAsync(
                        context.WorkspaceRoot,
                        plan.Goal,
                        cancellationToken,
                        ProjectContextOptions.FromSettings(settings.Current))
                    .ConfigureAwait(false);
                logger.LogDebug(
                    "Injected project reference: {Characters}/{Budget} chars, {Notes} note(s), map={HasMap}, {CodeReferences} code reference(s).",
                    reference.CharactersUsed,
                    reference.CharacterBudget,
                    reference.NotesIncluded,
                    reference.RepositoryMapIncluded,
                    reference.CodeReferencesIncluded);
                task = task with
                {
                    ProjectContext = plan.Steps.Count > 0
                        ? $"Current task plan:\n{ProjectContextService.Format(plan)}\n\n{reference.Text}"
                        : reference.Text,
                };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Project context could not be prepared.");
        }

        var result = await inner.RunAsync(task, context, progress, cancellationToken).ConfigureAwait(false);
        if (plan is not null)
        {
            try
            {
                var saved = await project.FinishAsync(context.WorkspaceRoot, sessionId,
                    result.Succeeded ? "completed" : "interrupted", CancellationToken.None).ConfigureAwait(false);
                if (saved.Steps.Count > 0)
                {
                    progress?.Report(new AgentEvent { Kind = AgentEventKind.ProjectPlanUpdated, Text = ProjectContextService.Format(saved) });
                }
            }
            catch (Exception ex) { logger.LogWarning(ex, "Could not save task plan status."); }
        }
        return result;
    }
}
