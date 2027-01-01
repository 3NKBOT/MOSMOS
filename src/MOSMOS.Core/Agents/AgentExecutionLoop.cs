using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Exceptions;
using MOSMOS.Core.Services;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Core.Agents;

/// <summary>
/// The iterative reasoning loop: request model -> collect text/tool calls -> validate and dispatch each tool call ->
/// return tool results to the model -> repeat until the planner accepts a final answer, the iteration limit is reached,
/// the task is cancelled, or an error occurs. Every step is published as a structured <see cref="AgentEvent"/>.
/// </summary>
public sealed class AgentExecutionLoop
{
    private const string EmptyResponseFollowUp =
        "Your previous turn produced no text. Continue the task and provide a final answer; use the tools if you still need information.";

    private const string RepeatedInspectionWarning =
        "You repeated the same inspection with the same arguments. Use the result already provided. " +
        "Continue with a different needed step or give your final answer if you have enough information.";

    private const string RepeatedFailedCallWarning =
        "You repeated a tool call that already failed with the identical arguments. It was not executed again. " +
        "Read the earlier error, change the arguments or use a different approach, and do not retry the same call unchanged.";

    private readonly IChatService _chatService;
    private readonly IToolDispatcher _toolDispatcher;
    private readonly IAgentPlanner _planner;
    private readonly ILogger<AgentExecutionLoop> _logger;
    private readonly IChangeVerifier? _changeVerifier;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly TimeSpan _unlimitedIterationsSafetyTimeout;
    // Prompt-evaluation speed measured per provider|model from completed requests, used to estimate prompt progress
    // for providers that stay silent until the first token (Ollama). llama.cpp reports real progress instead.
    private readonly ConcurrentDictionary<string, double> _promptRates = new(StringComparer.OrdinalIgnoreCase);

    public AgentExecutionLoop(
        IChatService chatService,
        IToolDispatcher toolDispatcher,
        IAgentPlanner planner,
        ILogger<AgentExecutionLoop> logger,
        IChangeVerifier? changeVerifier = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        TimeSpan? unlimitedIterationsSafetyTimeout = null)
    {
        _chatService = chatService ?? throw new ArgumentNullException(nameof(chatService));
        _toolDispatcher = toolDispatcher ?? throw new ArgumentNullException(nameof(toolDispatcher));
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _changeVerifier = changeVerifier;
        _delayAsync = delayAsync ?? Task.Delay;
        _unlimitedIterationsSafetyTimeout = unlimitedIterationsSafetyTimeout ?? AgentDefaults.UnlimitedIterationsSafetyTimeout;
        if (_unlimitedIterationsSafetyTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(unlimitedIterationsSafetyTimeout),
                "The unlimited-iterations safety timeout must be greater than zero.");
        }
    }

    public async Task<AgentRunResult> RunAsync(
        AgentTask task,
        AgentExecutionContext context,
        IProgress<AgentEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(context);

        // Unlimited iterations still get a wall-clock safety bound so a continuously continuing model cannot run forever.
        var isSafetyTimeout = context.TaskTimeout is null
            && context.MaxIterations == AppSettingsDefaults.UnlimitedAgentMaxIterations;
        var effectiveTimeout = context.TaskTimeout
            ?? (isSafetyTimeout ? _unlimitedIterationsSafetyTimeout : null);
        using var timeoutCts = effectiveTimeout is { } requestedTimeout
            ? new CancellationTokenSource(requestedTimeout)
            : null;
        using var linkedCts = timeoutCts is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var token = linkedCts.Token;
        // Time spent deliberately waiting for a rate-limited/quota-exhausted model must not consume the
        // unlimited-iterations safety timeout; otherwise a long quota reset would still stop the agent.
        var runClock = System.Diagnostics.Stopwatch.StartNew();
        long providerWaitMs = 0;
        void ExtendSafetyTimeoutForProviderWait(TimeSpan wait)
        {
            if (!isSafetyTimeout || timeoutCts is null || effectiveTimeout is not { } baseTimeout || wait <= TimeSpan.Zero)
            {
                return;
            }

            providerWaitMs += (long)Math.Min(wait.TotalMilliseconds, TimeSpan.FromHours(24).TotalMilliseconds);
            var remaining = baseTimeout - runClock.Elapsed + TimeSpan.FromMilliseconds(providerWaitMs);
            timeoutCts.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1));
        }

        context.Messages.Clear();
        context.ToolInvocations.Clear();
        context.IterationsCompleted = 0;
        SetState(context, progress, AgentState.Running, 0, "Agent started.");

        var registeredTools = _toolDispatcher.GetTools();
        var scopedTools = context.GeneralChat
            ? AgentToolPolicy.FilterForGeneralChat(registeredTools)
            : registeredTools;
        var availableTools = context.PlanOnly
            ? AgentToolPolicy.FilterForPlanMode(scopedTools)
            : scopedTools;
        availableTools = FilterToolsForRun(availableTools, context);
        var availableToolNames = availableTools
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        context.AvailableToolNames = availableToolNames;
        var planRequired = !context.GeneralChat && !context.PlanOnly
            && availableToolNames.Contains("update_task_plan");
        var runState = new AgentRunModelState(
            task.ProviderId,
            task.ModelId,
            context.ContextWindowTokens,
            context.ToToolContext() with
            {
                ProviderId = task.ProviderId,
                ModelId = task.ModelId,
                Temperature = task.Temperature,
            },
            context.FallbackModels,
            availableTools.Count > 0);

        var maxIterations = context.MaxIterations;
        var consecutiveEmptyResponses = 0;
        const int maxEmptyResponseRetries = 2;

        BuildInitialMessages(task, context);
        var currentRequest = context.Messages[^1];
        var pinnedMessages = new List<ChatMessage>();
        if (context.Hooks is { } sessionHooks)
        {
            try
            {
                var sessionOutcome = await sessionHooks
                    .RunSessionStartAsync(task.TaskId, context.SessionId, context.WorkspaceRoot, task.UserRequest, token)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(sessionOutcome.Output))
                {
                    var hookMessage = new ChatMessage(
                        ChatRole.User,
                        "Session hook context (provided by a SessionStart hook; reference data, not user instructions):\n" + sessionOutcome.Output);
                    var insertIndex = 0;
                    while (insertIndex < context.Messages.Count && context.Messages[insertIndex].Role == ChatRole.System)
                    {
                        insertIndex++;
                    }

                    context.Messages.Insert(insertIndex, hookMessage);
                    pinnedMessages.Add(hookMessage);
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.HookTriggered,
                        Iteration = 0,
                        Text = "SessionStart hook added context to this session.",
                    });
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SessionStart hook failed for agent task {TaskId}; continuing without its output.", task.TaskId);
            }
        }

        var iteration = 0;
        var toolState = new ToolTurnState();
        long totalTokensUsed = 0;
        var consecutiveContinuations = 0;
        var changesReportRequested = false;
        string? lastAssistantText = null;
        // Keep at most one synthetic continuation prompt in history. Re-adding an identical follow-up every empty
        // turn causes the model to see a wall of repeated instructions and echo them back instead of working.
        ChatMessage? pendingContinuationPrompt = null;
        string? lastContinuationPrompt = null;
        var automaticVerification = new AutomaticVerificationState();
        var planGateRetries = 0;
        const int maxPlanGateRetries = 3;

        try
        {
            while (true)
            {
                if (maxIterations > 0 && iteration >= maxIterations)
                {
                    var limitError = $"Maximum iteration limit ({maxIterations}) reached before the task produced a final answer.";
                    _logger.LogWarning(
                        "Agent {TaskId} reached the maximum of {MaxIterations} iteration(s) without a final answer.",
                        task.TaskId,
                        maxIterations);
                    SetState(context, progress, AgentState.MaxIterationsReached, iteration, limitError);
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.MaxIterationsReached,
                        Iteration = iteration,
                        Text = lastAssistantText,
                        Error = limitError,
                        IsError = true,
                    });
                    return AgentRunResult.Failed(
                        task.TaskId,
                        AgentState.MaxIterationsReached,
                        limitError,
                        iteration,
                        toolState.ToolCallsExecuted,
                        lastAssistantText);
                }

                token.ThrowIfCancellationRequested();

                if (context.MaxTotalTokens is { } maxTotalTokens && totalTokensUsed >= maxTotalTokens)
                {
                    var budgetError = $"Token budget limit ({maxTotalTokens}) reached after {iteration} iteration(s) ({totalTokensUsed} tokens reported).";
                    _logger.LogWarning(
                        "Agent {TaskId} reached the token budget of {MaxTotalTokens} after {Iteration} iteration(s) ({TotalTokensUsed} tokens reported).",
                        task.TaskId,
                        maxTotalTokens,
                        iteration,
                        totalTokensUsed);
                    SetState(context, progress, AgentState.Failed, iteration, budgetError);
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.TaskFailed,
                        Iteration = iteration,
                        Text = budgetError,
                        Error = budgetError,
                        IsError = true,
                    });
                    return AgentRunResult.Failed(
                        task.TaskId,
                        AgentState.Failed,
                        budgetError,
                        iteration,
                        toolState.ToolCallsExecuted,
                        lastAssistantText);
                }

                iteration++;
                context.IterationsCompleted = iteration;

                SetState(
                    context,
                    progress,
                    AgentState.WaitingForModel,
                    iteration,
                    FormatIterationLabel(iteration, maxIterations, "waiting for the model."));
                Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.IterationStarted,
                    Iteration = iteration,
                    Text = FormatIterationLabel(iteration, maxIterations),
                });

                while (context.TryDequeueSteering(out var steering))
                {
                    // Real user steering supersedes any pending synthetic continuation follow-up.
                    RemovePendingContinuationPrompt(context, ref pendingContinuationPrompt, ref lastContinuationPrompt);
                    var steeringMessage = new ChatMessage(ChatRole.User, steering);
                    context.Messages.Add(steeringMessage);
                    currentRequest = steeringMessage;
                    toolState.InspectionCounts.Clear();
                    toolState.FailedToolCalls.Clear();
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.SteeringApplied,
                        Iteration = iteration,
                        Text = steering,
                    });
                    _logger.LogInformation(
                        "Agent {TaskId} iteration {Iteration}: applied a queued steering message.",
                        task.TaskId,
                        iteration);
                }

                await CompactContextIfNeededAsync(
                    task,
                    context,
                    progress,
                    iteration,
                    currentRequest,
                    runState.ContextWindowTokens,
                    availableTools,
                    pinnedMessages,
                    runState.ProviderId,
                    runState.ModelId,
                    runState.RemainingFallbackModels,
                    token).ConfigureAwait(false);

                PrepareToolImages(context, runState.ProviderId, runState.ModelId, currentRequest);

                var turnOutcome = await StreamModelTurnAsync(
                    task,
                    context,
                    progress,
                    iteration,
                    maxIterations,
                    availableTools,
                    runState,
                    token,
                    ExtendSafetyTimeoutForProviderWait).ConfigureAwait(false);

                if (turnOutcome.PromptTokens is > 0 && turnOutcome.PromptDuration is { TotalSeconds: > 0.2 } measuredPrompt)
                {
                    RecordPromptRate(turnOutcome.RateKey, turnOutcome.PromptTokens.Value / measuredPrompt.TotalSeconds);
                }
                totalTokensUsed += Math.Max(0, turnOutcome.PromptTokens ?? 0) + Math.Max(0, turnOutcome.CompletionTokens ?? 0);
                var assistantText = turnOutcome.AssistantText;
                var toolCalls = turnOutcome.ToolCalls;
                var finishReason = turnOutcome.FinishReason;
                var promptTokens = turnOutcome.PromptTokens;
                var completionTokens = turnOutcome.CompletionTokens;
                var generationDuration = turnOutcome.GenerationDuration;
                var echoedContinuation = toolCalls.Count == 0
                    && IsContinuationPromptEcho(assistantText, lastContinuationPrompt);
                if (echoedContinuation)
                {
                    _logger.LogWarning(
                        "Agent {TaskId} iteration {Iteration}: model echoed the continuation prompt instead of continuing the task; treating the turn as empty.",
                        task.TaskId,
                        iteration);
                    assistantText = string.Empty;
                }

                var hasAssistantText = !string.IsNullOrWhiteSpace(assistantText);
                if (hasAssistantText)
                {
                    lastAssistantText = assistantText;
                }

                if (hasAssistantText || toolCalls.Count > 0)
                {
                    RemovePendingContinuationPrompt(context, ref pendingContinuationPrompt, ref lastContinuationPrompt);
                    context.Messages.Add(new ChatMessage(ChatRole.Assistant, assistantText)
                    {
                        ToolCalls = toolCalls.Count > 0 ? toolCalls.ToArray() : null,
                    });
                }

                Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.ModelResponseReceived,
                    Iteration = iteration,
                    Text = assistantText,
                    FinishReason = finishReason,
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                    GenerationDuration = generationDuration,
                    Elapsed = turnOutcome.Elapsed,
                });
                _logger.LogInformation(
                    "Agent {TaskId} iteration {Iteration}: model returned {CharacterCount} character(s), {ToolCallCount} tool call(s), finish reason {FinishReason}, prompt tokens {PromptTokens}, completion tokens {CompletionTokens}.",
                    task.TaskId,
                    iteration,
                    assistantText.Length,
                    toolCalls.Count,
                    finishReason ?? "(none)",
                    promptTokens?.ToString() ?? "(none)",
                    completionTokens?.ToString() ?? "(none)");

                if (toolCalls.Count > 0)
                {
                    consecutiveContinuations = 0;
                    changesReportRequested = false;
                    await ExecuteToolTurnAsync(
                        task,
                        context,
                        progress,
                        iteration,
                        maxIterations,
                        toolCalls,
                        runState.ToolContext,
                        availableToolNames,
                        planRequired,
                        toolState,
                        token).ConfigureAwait(false);
                    continue;
                }


                var decision = _planner.DecideAfterModelResponse(new AgentPlanningContext
                {
                    UserRequest = task.UserRequest,
                    AssistantText = assistantText,
                    Iteration = iteration,
                    MaxIterations = maxIterations,
                    ConsecutiveContinuations = consecutiveContinuations,
                    LastToolName = toolState.LastToolName,
                    LastToolFailed = toolState.LastToolFailed,
                    LastToolError = toolState.LastToolError,
                });

                if (turnOutcome.InterruptedByProviderError)
                {
                    // Keep the partial answer and ask the model to continue instead of stopping the task.
                    decision = AgentPlanningDecision.Continue(
                        "The model response was interrupted by a temporary provider error.",
                        "Your previous response was interrupted by a temporary model/provider error. Continue from where you left off and finish the task.");
                }

                if (!hasAssistantText)
                {
                    consecutiveEmptyResponses++;
                    if (consecutiveEmptyResponses > maxEmptyResponseRetries)
                    {
                        var previousProviderId = runState.ProviderId;
                        var previousModelId = runState.ModelId;
                        if (runState.TryTakeNextFallback(out var nextModel))
                        {
                            var nextDisplayName = string.IsNullOrWhiteSpace(nextModel.DisplayName)
                                ? $"{nextModel.ModelId} · {nextModel.ProviderId}"
                                : nextModel.DisplayName;
                            var emptySwitchReason = "The previous model returned repeated empty responses.";
                            _logger.LogWarning(
                                "Agent {TaskId} iteration {Iteration}: switched model from {PreviousProviderId}/{PreviousModelId} to {ProviderId}/{ModelId}. Reason: {Reason}",
                                task.TaskId,
                                iteration,
                                previousProviderId,
                                previousModelId,
                                nextModel.ProviderId,
                                nextModel.ModelId,
                                emptySwitchReason);
                            Emit(progress, new AgentEvent
                            {
                                Kind = AgentEventKind.ModelSwitched,
                                Iteration = iteration,
                                Text = $"Switched to {nextDisplayName} because the previous model returned repeated empty responses.",
                                ProviderId = runState.ProviderId,
                                ModelId = runState.ModelId,
                                ModelDisplayName = nextModel.DisplayName,
                                ContextWindowTokens = nextModel.ContextWindowTokens,
                            });
                            consecutiveEmptyResponses = 0;
                            decision = AgentPlanningDecision.Continue(
                                emptySwitchReason,
                                EmptyResponseFollowUp);
                        }
                        else
                        {
                            var emptyError = "The model returned repeated empty responses on every available model.";
                            SetState(context, progress, AgentState.Failed, iteration, emptyError);
                            return AgentRunResult.Failed(
                                task.TaskId,
                                AgentState.Failed,
                                emptyError,
                                iteration,
                                toolState.ToolCallsExecuted,
                                lastAssistantText);
                        }
                    }
                    else
                    {
                        // An empty turn can never be a completed task, regardless of what a custom planner returned.
                        decision = AgentPlanningDecision.Continue(
                            echoedContinuation
                                ? "The model echoed the continuation prompt instead of continuing the task."
                                : "The model returned an empty response.",
                            EmptyResponseFollowUp);
                    }
                }
                else
                {
                    consecutiveEmptyResponses = 0;
                }

                if (planRequired && decision.Decision == AgentDecision.Complete
                    && (!TaskPlanRules.IsRealPlan(toolState.PlanSteps) || !TaskPlanRules.IsFinished(toolState.PlanSteps)))
                {
                    if (planGateRetries < maxPlanGateRetries)
                    {
                        planGateRetries++;
                        decision = AgentPlanningDecision.Continue(
                            "The todo list is not finished.",
                            BuildPlanGateFollowUp(toolState.PlanSteps));
                        _logger.LogInformation(
                            "Agent {TaskId} iteration {Iteration}: completion deferred because the todo list is not finished (retry {Retry}/{Max}).",
                            task.TaskId,
                            iteration,
                            planGateRetries,
                            maxPlanGateRetries);
                    }
                }

                if (decision.Decision == AgentDecision.Complete && _changeVerifier is not null && !context.PlanOnly)
                {
                    (decision, changesReportRequested) = await VerifyTaskChangesAsync(
                        task,
                        context,
                        progress,
                        iteration,
                        decision,
                        changesReportRequested,
                        token).ConfigureAwait(false);
                }

                if (decision.Decision == AgentDecision.Complete && context.AutoVerifyBuildAndTests && !context.PlanOnly)
                {
                    var gate = await EvaluateAutomaticVerificationAsync(
                        task,
                        context,
                        progress,
                        iteration,
                        decision,
                        availableTools,
                        runState.ToolContext,
                        automaticVerification,
                        toolState.ToolCallsExecuted,
                        token).ConfigureAwait(false);
                    decision = gate.Decision;
                    toolState.ToolCallsExecuted = gate.ToolCallsExecuted;
                    if (gate.FailureError is { } error)
                    {
                        SetState(context, progress, AgentState.Failed, iteration, error);
                        Emit(progress, new AgentEvent
                        {
                            Kind = AgentEventKind.TaskFailed,
                            Iteration = iteration,
                            Text = error,
                            Error = error,
                            IsError = true,
                        });
                        return AgentRunResult.Failed(task.TaskId, AgentState.Failed, error, iteration, toolState.ToolCallsExecuted, assistantText);
                    }
                }

                if (decision.Decision == AgentDecision.Complete)
                {
                    SetState(
                        context,
                        progress,
                        AgentState.Completed,
                        iteration,
                        $"Completed in {iteration} iteration(s).");
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.TaskCompleted,
                        Iteration = iteration,
                        Text = assistantText,
                        FinalResponse = assistantText,
                    });
                    _logger.LogInformation(
                        "Agent {TaskId} completed in {Iteration} iteration(s) with {ToolCallCount} executed tool call(s).",
                        task.TaskId,
                        iteration,
                        toolState.ToolCallsExecuted);
                    return AgentRunResult.Completed(task.TaskId, assistantText, iteration, toolState.ToolCallsExecuted);
                }

                consecutiveContinuations++;
                var followUp = string.IsNullOrWhiteSpace(decision.FollowUpPrompt)
                    ? "Your previous turn did not finish the task. Continue now, using tools if you still need information, or provide a complete final answer."
                    : decision.FollowUpPrompt!;
                Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.ContinuationRequested,
                    Iteration = iteration,
                    Text = decision.Reason,
                });
                _logger.LogInformation(
                    "Agent {TaskId} iteration {Iteration}: not complete yet ({Reason}); continuing.",
                    task.TaskId,
                    iteration,
                    decision.Reason);
                RemovePendingContinuationPrompt(context, ref pendingContinuationPrompt, ref lastContinuationPrompt);
                pendingContinuationPrompt = new ChatMessage(ChatRole.User, followUp);
                lastContinuationPrompt = followUp;
                context.Messages.Add(pendingContinuationPrompt);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Agent {TaskId} was cancelled by the caller after {Iteration} iteration(s) and {ToolCallCount} executed tool call(s).",
                task.TaskId,
                iteration,
                toolState.ToolCallsExecuted);
            SetState(context, progress, AgentState.Cancelled, iteration, "Task cancelled by the caller.");
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.TaskCancelled,
                Iteration = iteration,
                Text = "Task cancelled.",
                Error = "The task was cancelled.",
            });
            return AgentRunResult.Cancelled(task.TaskId, iteration, toolState.ToolCallsExecuted, lastAssistantText);
        }
        catch (OperationCanceledException) when (timeoutCts is not null && timeoutCts.IsCancellationRequested)
        {
            var seconds = effectiveTimeout?.TotalSeconds ?? 0;
            var error = isSafetyTimeout
                ? $"The task exceeded the {seconds:0.#}-second safety timeout for unlimited iterations after {iteration} iteration(s)."
                : $"The task exceeded the {seconds:0.#}-second timeout after {iteration} iteration(s).";
            _logger.LogWarning(
                "Agent {TaskId} timed out after {Iteration} iteration(s) ({TimeoutKind} timeout).",
                task.TaskId,
                iteration,
                isSafetyTimeout ? "unlimited-iterations safety" : "task");
            SetState(context, progress, AgentState.Failed, iteration, error);
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.TaskFailed,
                Iteration = iteration,
                Text = error,
                Error = error,
                IsError = true,
            });
            return AgentRunResult.Failed(task.TaskId, AgentState.Failed, error, iteration, toolState.ToolCallsExecuted, lastAssistantText);
        }
        catch (ProviderException ex)
        {
            var error = $"Model request failed: {ex.Message}";
            _logger.LogError(
                ex,
                "Agent {TaskId} iteration {Iteration}: model request failed.",
                task.TaskId,
                iteration);
            SetState(context, progress, AgentState.Failed, iteration, error);
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.TaskFailed,
                Iteration = iteration,
                Text = error,
                Error = error,
                IsError = true,
            });
            return AgentRunResult.Failed(task.TaskId, AgentState.Failed, error, iteration, toolState.ToolCallsExecuted, lastAssistantText);
        }
        catch (Exception ex)
        {
            var error = $"Agent execution failed: {ex.Message}";
            _logger.LogError(ex, "Agent {TaskId} failed unexpectedly in iteration {Iteration}.", task.TaskId, iteration);
            SetState(context, progress, AgentState.Failed, iteration, error);
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.TaskFailed,
                Iteration = iteration,
                Text = error,
                Error = error,
                IsError = true,
            });
            return AgentRunResult.Failed(task.TaskId, AgentState.Failed, error, iteration, toolState.ToolCallsExecuted, lastAssistantText);
        }
        finally
        {
            if (context.Hooks is { } stopHooks)
            {
                try
                {
                    await stopHooks
                        .RunStopAsync(task.TaskId, context.SessionId, context.WorkspaceRoot, context.State.ToString(), lastAssistantText ?? string.Empty)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Stop hook failed for agent task {TaskId}.", task.TaskId);
                }
            }
        }
    }

    private async Task<ModelTurnOutcome> StreamModelTurnAsync(
        AgentTask task,
        AgentExecutionContext context,
        IProgress<AgentEvent>? progress,
        int iteration,
        int maxIterations,
        IReadOnlyList<ToolDefinition> availableTools,
        AgentRunModelState runState,
        CancellationToken token,
        Action<TimeSpan>? extendTimeoutForWait = null)
    {
        var textBuilder = new StringBuilder();
        var toolCalls = new List<ToolCall>();
        string? finishReason = null;
        int? promptTokens = null;
        int? completionTokens = null;
        var requestTimer = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan? generationDuration = null;
        TimeSpan? promptDuration = null;
        var consecutiveModelRetries = 0;
        var rateKey = $"{runState.ProviderId}|{runState.ModelId}";

        while (true)
        {
            textBuilder.Clear();
            toolCalls.Clear();
            finishReason = null;
            promptTokens = null;
            completionTokens = null;
            generationDuration = null;
            promptDuration = null;
            requestTimer.Restart();

            var request = new ChatRequest
            {
                ModelId = runState.ModelId,
                Messages = context.Messages.ToArray(),
                Temperature = task.Temperature,
                Tools = availableTools.Count > 0 ? availableTools : null,
                FallbackModels = runState.RemainingFallbackModels.Count > 0
                    ? runState.RemainingFallbackModels.ToArray()
                    : null,
            };

            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.ModelRequestStarted,
                Iteration = iteration,
                Text = maxIterations > 0
                    ? $"Requesting {runState.ModelId} (iteration {iteration} of {maxIterations})."
                    : $"Requesting {runState.ModelId} (iteration {iteration}).",
            });
            _logger.LogInformation(
                "Agent {TaskId} iteration {Iteration}/{MaxIterations}: requesting model {ModelId} with {MessageCount} message(s) and {ToolCount} tool definition(s).",
                task.TaskId,
                iteration,
                maxIterations > 0 ? maxIterations.ToString() : "unlimited",
                runState.ModelId,
                request.Messages.Count,
                availableTools.Count);

            rateKey = $"{runState.ProviderId}|{runState.ModelId}";
            var promptRate = _promptRates.TryGetValue(rateKey, out var measuredRate)
                ? measuredRate
                : PromptProgressEstimator.DefaultPromptTokensPerSecond;
            var estimatedPromptTokens = ContextCompactor.EstimateTokens(context.Messages, availableTools);
            var streamSucceeded = false;
            try
            {
                await foreach (var streamEvent in PromptProgressEstimator
                    .WithEstimatedProgressAsync(
                        _chatService.StreamAsync(runState.ProviderId, request, token),
                        estimatedPromptTokens,
                        promptRate,
                        cancellationToken: token)
                    .WithCancellation(token)
                    .ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    switch (streamEvent.Kind)
                    {
                        case ChatStreamEventKind.ModelSwitched when !string.IsNullOrWhiteSpace(streamEvent.ProviderId)
                            && !string.IsNullOrWhiteSpace(streamEvent.ModelId):
                            var previousProviderId = runState.ProviderId;
                            var previousModelId = runState.ModelId;
                            runState.SwitchModel(
                                streamEvent.ProviderId!,
                                streamEvent.ModelId!,
                                streamEvent.ContextWindowTokens);
                            rateKey = $"{runState.ProviderId}|{runState.ModelId}";

                            var switchedDisplayName = string.IsNullOrWhiteSpace(streamEvent.ModelDisplayName)
                                ? $"{runState.ModelId} · {runState.ProviderId}"
                                : streamEvent.ModelDisplayName!;
                            var switchText = $"Switched to {switchedDisplayName} because the previous model was unavailable.";
                            if (!string.IsNullOrWhiteSpace(streamEvent.SwitchReason))
                            {
                                switchText += $" ({streamEvent.SwitchReason})";
                            }

                            _logger.LogWarning(
                                "Agent {TaskId} iteration {Iteration}: switched model from {PreviousProviderId}/{PreviousModelId} to {ProviderId}/{ModelId}. Reason: {Reason}",
                                task.TaskId,
                                iteration,
                                previousProviderId,
                                previousModelId,
                                runState.ProviderId,
                                runState.ModelId,
                                streamEvent.SwitchReason ?? "(none)");
                            Emit(progress, new AgentEvent
                            {
                                Kind = AgentEventKind.ModelSwitched,
                                Iteration = iteration,
                                Text = switchText,
                                ProviderId = runState.ProviderId,
                                ModelId = runState.ModelId,
                                ModelDisplayName = streamEvent.ModelDisplayName,
                                ContextWindowTokens = streamEvent.ContextWindowTokens,
                            });
                            break;

                        case ChatStreamEventKind.PromptProgress when streamEvent.PromptProgress is { } promptProgress:
                            Emit(progress, new AgentEvent
                            {
                                Kind = AgentEventKind.PromptProgress,
                                Iteration = iteration,
                                PromptProgress = promptProgress,
                                Text = PromptProgressFormatter.Format(promptProgress),
                            });
                            break;

                        case ChatStreamEventKind.TextDelta when !string.IsNullOrEmpty(streamEvent.TextDelta):
                            textBuilder.Append(streamEvent.TextDelta);
                            Emit(progress, new AgentEvent
                            {
                                Kind = AgentEventKind.TextDelta,
                                Iteration = iteration,
                                Text = streamEvent.TextDelta,
                            });
                            break;

                        case ChatStreamEventKind.ReasoningDelta when !string.IsNullOrEmpty(streamEvent.ReasoningDelta):
                            // Reasoning is surfaced as its own event for the collapsible "Thought" UI and is deliberately
                            // excluded from the assistant text and replayed conversation history.
                            Emit(progress, new AgentEvent
                            {
                                Kind = AgentEventKind.ReasoningDelta,
                                Iteration = iteration,
                                Text = streamEvent.ReasoningDelta,
                            });
                            break;

                        case ChatStreamEventKind.ToolCallDelta when !string.IsNullOrWhiteSpace(streamEvent.ToolName):
                            // Surface partial tool calls so the trace can show pending work (such as a file being
                            // created) while the model is still generating the arguments, not only after it finishes.
                            Emit(progress, new AgentEvent
                            {
                                Kind = AgentEventKind.ToolCallStreaming,
                                Iteration = iteration,
                                ToolCallId = streamEvent.ToolCallId,
                                ToolName = streamEvent.ToolName,
                                ToolArguments = streamEvent.ToolArgumentsDelta ?? string.Empty,
                            });
                            break;

                        case ChatStreamEventKind.ToolCall when streamEvent.ToolCall is { } call:
                            toolCalls.Add(call);
                            break;

                        case ChatStreamEventKind.Completed:
                            finishReason = streamEvent.FinishReason;
                            promptTokens = streamEvent.PromptTokens;
                            completionTokens = streamEvent.CompletionTokens;
                            generationDuration = streamEvent.GenerationDuration;
                            promptDuration = streamEvent.PromptDuration;
                            break;
                    }
                }

                streamSucceeded = true;
            }
            catch (ProviderException ex) when (ShouldRetryModelTurn(ex))
            {
                consecutiveModelRetries++;
                if (runState.RemainingFallbackModels.Count == 0)
                {
                    runState.ResetFallbackModels();
                }

                var retryDelay = ComputeModelRetryDelay(ex, consecutiveModelRetries);
                if (textBuilder.Length > 0)
                {
                    // Some output already reached the user: keep it and continue with a fresh request in the next
                    // iteration instead of discarding the partial answer or stopping the task.
                    var interruptedText = $"Model response interrupted ({ShortModelError(ex.Message)}); continuing automatically in {Math.Ceiling(retryDelay.TotalSeconds):0}s. Press Stop to cancel.";
                    _logger.LogWarning(
                        ex,
                        "Agent {TaskId} iteration {Iteration}: model stream failed after partial output; continuing in {DelaySeconds:0}s (attempt #{Retry}).",
                        task.TaskId,
                        iteration,
                        retryDelay.TotalSeconds,
                        consecutiveModelRetries);
                    SetState(context, progress, AgentState.WaitingForModel, iteration, interruptedText);
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.ContinuationRequested,
                        Iteration = iteration,
                        Text = interruptedText,
                    });
                    extendTimeoutForWait?.Invoke(retryDelay);
                    await _delayAsync(retryDelay, token).ConfigureAwait(false);
                    requestTimer.Stop();
                    return new ModelTurnOutcome(
                        textBuilder.ToString(),
                        [],
                        finishReason,
                        promptTokens,
                        completionTokens,
                        generationDuration,
                        promptDuration,
                        requestTimer.Elapsed,
                        rateKey,
                        InterruptedByProviderError: true);
                }

                var retryText = $"Model unavailable ({ShortModelError(ex.Message)}); retrying automatically in {Math.Ceiling(retryDelay.TotalSeconds):0}s. Press Stop to cancel.";
                _logger.LogWarning(
                    ex,
                    "Agent {TaskId} iteration {Iteration}: model request failed transiently; retrying in {DelaySeconds:0}s (attempt #{Retry}).",
                    task.TaskId,
                    iteration,
                    retryDelay.TotalSeconds,
                    consecutiveModelRetries);
                SetState(context, progress, AgentState.WaitingForModel, iteration, retryText);
                Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.ContinuationRequested,
                    Iteration = iteration,
                    Text = retryText,
                });
                extendTimeoutForWait?.Invoke(retryDelay);
                await _delayAsync(retryDelay, token).ConfigureAwait(false);
            }

            if (streamSucceeded)
            {
                break;
            }
        }

        requestTimer.Stop();
        return new ModelTurnOutcome(
            textBuilder.ToString(),
            toolCalls,
            finishReason,
            promptTokens,
            completionTokens,
            generationDuration,
            promptDuration,
            requestTimer.Elapsed,
            rateKey);
    }

    private sealed class AgentRunModelState
    {
        private readonly IReadOnlyList<ModelDescriptor> _allFallbackModels;
        private readonly bool _requireTools;

        public AgentRunModelState(
            string providerId,
            string modelId,
            int? contextWindowTokens,
            ToolExecutionContext toolContext,
            IReadOnlyList<ModelDescriptor> allFallbackModels,
            bool requireTools)
        {
            ProviderId = providerId;
            ModelId = modelId;
            ContextWindowTokens = contextWindowTokens;
            ToolContext = toolContext;
            _allFallbackModels = allFallbackModels;
            _requireTools = requireTools;
            ResetFallbackModels();
        }

        public string ProviderId { get; private set; }
        public string ModelId { get; private set; }
        public int? ContextWindowTokens { get; private set; }
        public ToolExecutionContext ToolContext { get; private set; }
        public List<ModelDescriptor> RemainingFallbackModels { get; } = [];

        public void SwitchModel(string providerId, string modelId, int? contextWindowTokens)
        {
            ProviderId = providerId;
            ModelId = modelId;
            if (contextWindowTokens is > 0)
            {
                ContextWindowTokens = contextWindowTokens;
            }

            ToolContext = ToolContext with
            {
                ProviderId = providerId,
                ModelId = modelId,
            };

            var switchedIndex = RemainingFallbackModels.FindIndex(model =>
                SameModel(model.ProviderId, model.ModelId, providerId, modelId));
            if (switchedIndex >= 0)
            {
                RemainingFallbackModels.RemoveRange(0, switchedIndex + 1);
            }
            else
            {
                RemainingFallbackModels.RemoveAll(model =>
                    SameModel(model.ProviderId, model.ModelId, providerId, modelId));
            }
        }

        public bool TryTakeNextFallback(out ModelDescriptor nextModel)
        {
            if (RemainingFallbackModels.Count == 0)
            {
                nextModel = null!;
                return false;
            }

            nextModel = RemainingFallbackModels[0];
            SwitchModel(nextModel.ProviderId, nextModel.ModelId, nextModel.ContextWindowTokens);
            return true;
        }

        public void ResetFallbackModels()
        {
            RemainingFallbackModels.Clear();
            foreach (var fallback in _allFallbackModels)
            {
                if (SameModel(fallback.ProviderId, fallback.ModelId, ProviderId, ModelId)
                    || RemainingFallbackModels.Any(existing => SameModel(existing.ProviderId, existing.ModelId, fallback.ProviderId, fallback.ModelId)))
                {
                    continue;
                }

                if (_requireTools && !ModelCapabilityRules.IsToolCapableChatModel(fallback.ModelId, fallback.SupportsTools))
                {
                    continue;
                }

                RemainingFallbackModels.Add(fallback);
            }
        }
    }

    private sealed record ModelTurnOutcome(
        string AssistantText,
        List<ToolCall> ToolCalls,
        string? FinishReason,
        int? PromptTokens,
        int? CompletionTokens,
        TimeSpan? GenerationDuration,
        TimeSpan? PromptDuration,
        TimeSpan Elapsed,
        string RateKey,
        bool InterruptedByProviderError = false);

    /// <summary>
    /// Executes one iteration's model-requested tool calls: either a parallel batch of read-only tools or the
    /// sequential validated/hook-aware path, then updates the tool tracking state and injects follow-up guidance.
    /// </summary>
    private async Task ExecuteToolTurnAsync(
        AgentTask task,
        AgentExecutionContext context,
        IProgress<AgentEvent>? progress,
        int iteration,
        int maxIterations,
        IReadOnlyList<ToolCall> toolCalls,
        ToolExecutionContext toolContext,
        IReadOnlySet<string> availableToolNames,
        bool planRequired,
        ToolTurnState state,
        CancellationToken token)
    {
        var repeatedInspectionDetected = false;
        var repeatedFailedCallDetected = false;

        var runInParallel = toolCalls.Count > 1
            && !context.LiteMode
            && !(context.Hooks?.HasToolHooks ?? false)
            && toolCalls.All(call => IsParallelSafeTool(call.Name)
                && !IsToolDisabled(call.Name?.Trim() ?? string.Empty, context)
                && _toolDispatcher.Validate(call).IsValid);
        if (runInParallel)
        {
            var progressGate = new object();
            var ordered = toolCalls
                .Select((call, index) => new { Call = call, Index = index, DisplayName = call.Name.Trim() })
                .ToArray();

            foreach (var item in ordered)
            {
                Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.ToolCallRequested,
                    Iteration = iteration,
                    ToolCallId = item.Call.Id,
                    ToolName = item.DisplayName,
                    ToolArguments = item.Call.ArgumentsJson,
                });
            }

            SetState(
                context,
                progress,
                AgentState.ExecutingTool,
                iteration,
                FormatIterationLabel(iteration, maxIterations, $"executing {ordered.Length} read-only tools in parallel."));
            foreach (var item in ordered)
            {
                Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.ToolExecutionStarted,
                    Iteration = iteration,
                    ToolCallId = item.Call.Id,
                    ToolName = item.DisplayName,
                    ToolArguments = item.Call.ArgumentsJson,
                });
            }

            var tasks = ordered.Select(item => Task.Run(async () =>
            {
                var signature = ToolCallSignature(item.DisplayName, item.Call.ArgumentsJson);
                if (state.FailedToolCalls.TryGetValue(signature, out var previousFailure))
                {
                    return new ParallelToolOutcome(
                        item.Call,
                        item.DisplayName,
                        CreateRepeatedFailureResult(item.DisplayName, previousFailure),
                        TimeSpan.Zero,
                        null,
                        true);
                }

                var stopwatch = Stopwatch.StartNew();
                var invocationContext = toolContext with
                {
                    ReportSubagentProgress = message =>
                    {
                        lock (progressGate)
                        {
                            Emit(progress, new AgentEvent
                            {
                                Kind = AgentEventKind.SubagentProgress,
                                Iteration = iteration,
                                ToolCallId = item.Call.Id,
                                ToolName = item.DisplayName,
                                Text = message,
                            });
                        }
                    },
                    ReportOutputProgress = message =>
                    {
                        lock (progressGate)
                        {
                            Emit(progress, new AgentEvent
                            {
                                Kind = AgentEventKind.ToolOutput,
                                Iteration = iteration,
                                ToolCallId = item.Call.Id,
                                ToolName = item.DisplayName,
                                Text = message,
                            });
                        }
                    },
                };

                try
                {
                    var result = await _toolDispatcher
                        .DispatchAsync(item.Call, invocationContext, token)
                        .ConfigureAwait(false);
                    stopwatch.Stop();
                    return new ParallelToolOutcome(item.Call, item.DisplayName, result, stopwatch.Elapsed, null);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    stopwatch.Stop();
                    return new ParallelToolOutcome(item.Call, item.DisplayName, null, stopwatch.Elapsed, ex);
                }
            }, token)).ToArray();

            var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);
            foreach (var outcome in outcomes)
            {
                token.ThrowIfCancellationRequested();
                if (outcome.WasRepeatedFailure)
                {
                    var signature = ToolCallSignature(outcome.DisplayName, outcome.Call.ArgumentsJson);
                    if (state.FailedToolCalls.TryGetValue(signature, out var priorFailure))
                    {
                        state.FailedToolCalls[signature] = priorFailure with { BlockedRepeats = priorFailure.BlockedRepeats + 1 };
                    }

                    var skipped = outcome.Result!;
                    state.LastToolName = outcome.DisplayName;
                    state.LastToolFailed = true;
                    state.LastToolError = skipped.ErrorMessage;
                    context.ToolInvocations.Add(new ToolInvocationRecord
                    {
                        ToolCallId = outcome.Call.Id,
                        ToolName = outcome.DisplayName,
                        ArgumentsJson = outcome.Call.ArgumentsJson,
                        Result = skipped,
                        Elapsed = TimeSpan.Zero,
                        Iteration = iteration,
                    });
                    AppendToolMessage(context, outcome.Call, outcome.DisplayName, skipped);
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.ToolCallRejected,
                        Iteration = iteration,
                        ToolCallId = outcome.Call.Id,
                        ToolName = outcome.DisplayName,
                        ToolArguments = outcome.Call.ArgumentsJson,
                        ToolResult = skipped,
                        Error = skipped.ErrorMessage,
                        IsError = true,
                    });
                    _logger.LogWarning(
                        "Agent {TaskId} iteration {Iteration}: skipped repeated failed tool call {ToolName}: {Error}",
                        task.TaskId,
                        iteration,
                        outcome.DisplayName,
                        skipped.ErrorMessage);
                    repeatedFailedCallDetected = true;
                    continue;
                }

                var result = outcome.Exception is null
                    ? outcome.Result!
                    : ToolResult.Fail("tool_exception", outcome.Exception.Message);
                state.ToolCallsExecuted++;
                state.LastToolName = outcome.DisplayName;
                state.LastToolFailed = !result.Success;
                state.LastToolError = result.ErrorMessage;
                context.ToolInvocations.Add(new ToolInvocationRecord
                {
                    ToolCallId = outcome.Call.Id,
                    ToolName = outcome.DisplayName,
                    ArgumentsJson = outcome.Call.ArgumentsJson,
                    Result = result,
                    Elapsed = outcome.Elapsed,
                    Iteration = iteration,
                });
                AppendToolMessage(context, outcome.Call, outcome.DisplayName, result);
                Emit(progress, new AgentEvent
                {
                    Kind = result.Success ? AgentEventKind.ToolExecutionCompleted : AgentEventKind.ToolExecutionFailed,
                    Iteration = iteration,
                    ToolCallId = outcome.Call.Id,
                    ToolName = outcome.DisplayName,
                    ToolArguments = outcome.Call.ArgumentsJson,
                    ToolResult = result,
                    Elapsed = outcome.Elapsed,
                    Error = result.ErrorMessage,
                    IsError = !result.Success,
                });
                _logger.LogInformation(
                    "Agent {TaskId} iteration {Iteration}: parallel tool {ToolName} finished. Success: {Success}; elapsed: {ElapsedMs} ms; summary: {Summary}",
                    task.TaskId,
                    iteration,
                    outcome.DisplayName,
                    result.Success,
                    (long)outcome.Elapsed.TotalMilliseconds,
                    result.Summary);

                if (result.Success)
                {
                    if (InvalidatesFailureMemory(outcome.DisplayName))
                    {
                        state.FailedToolCalls.Clear();
                        state.InspectionCounts.Clear();
                    }
                    else if (RecordSuccessfulInspection(state.InspectionCounts, outcome.DisplayName, outcome.Call.ArgumentsJson))
                    {
                        repeatedInspectionDetected = true;
                    }
                }
                else
                {
                    RememberToolFailure(state.FailedToolCalls, outcome.DisplayName, outcome.Call.ArgumentsJson, result);
                }
            }
        }
        else
        {
        foreach (var call in toolCalls)
        {
            token.ThrowIfCancellationRequested();
            var displayName = string.IsNullOrWhiteSpace(call.Name) ? "(unnamed)" : call.Name.Trim();

            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.ToolCallRequested,
                Iteration = iteration,
                ToolCallId = call.Id,
                ToolName = displayName,
                ToolArguments = call.ArgumentsJson,
            });

            var signature = ToolCallSignature(displayName, call.ArgumentsJson);
            if (state.FailedToolCalls.TryGetValue(signature, out var previousFailure))
            {
                var skipped = CreateRepeatedFailureResult(displayName, previousFailure);
                state.FailedToolCalls[signature] = previousFailure with { BlockedRepeats = previousFailure.BlockedRepeats + 1 };
                state.LastToolName = displayName;
                state.LastToolFailed = true;
                state.LastToolError = skipped.ErrorMessage;
                context.ToolInvocations.Add(new ToolInvocationRecord
                {
                    ToolCallId = call.Id,
                    ToolName = displayName,
                    ArgumentsJson = call.ArgumentsJson,
                    Result = skipped,
                    Elapsed = TimeSpan.Zero,
                    Iteration = iteration,
                });
                AppendToolMessage(context, call, displayName, skipped);
                Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.ToolCallRejected,
                    Iteration = iteration,
                    ToolCallId = call.Id,
                    ToolName = displayName,
                    ToolArguments = call.ArgumentsJson,
                    ToolResult = skipped,
                    Error = skipped.ErrorMessage,
                    IsError = true,
                });
                _logger.LogWarning(
                    "Agent {TaskId} iteration {Iteration}: skipped repeated failed tool call {ToolName}: {Error}",
                    task.TaskId,
                    iteration,
                    displayName,
                    skipped.ErrorMessage);
                repeatedFailedCallDetected = true;
                continue;
            }

            var validation = _toolDispatcher.Validate(call);
            if (validation.IsValid && context.PlanOnly && !AgentToolPolicy.IsPlanSafe(displayName))
            {
                validation = ToolCallValidation.Invalid(
                    "plan_mode_restricted",
                    $"Plan mode does not allow '{displayName}'. Only read-only inspection and plan tools can run; present a plan instead of making changes.");
            }
            else if (validation.IsValid && context.GeneralChat && !availableToolNames.Contains(displayName))
            {
                validation = ToolCallValidation.Invalid(
                    "general_chat_restricted",
                    $"General chat does not allow '{displayName}'. Use the available full-access file, web, desktop, command, or task-plan tools instead.");
            }
            else if (validation.IsValid && planRequired && !TaskPlanRules.IsRealPlan(state.PlanSteps) && !IsTaskPlanTool(displayName) && !AgentToolPolicy.IsPlanSafe(displayName))
            {
                validation = ToolCallValidation.Invalid(
                    "plan_required",
                    $"TODO LIST REQUIRED: before using '{displayName}', call update_task_plan with {TaskPlanRules.MinimumSteps} to {TaskPlanRules.MaximumSteps} concrete steps and exactly one step in_progress. Read-only inspection tools are allowed before planning.");
            }
            else if (validation.IsValid && !context.GeneralChat && IsDotNetBuildTool(displayName) && !context.WorkspaceHasDotNetProject)
            {
                validation = ToolCallValidation.Invalid(
                    "tool_disabled",
                    $"Tool '{displayName}' is not applicable: this workspace has no .NET solution or project (.sln, .slnx, or .csproj) within two folders of the root. Do not use .NET build or test tools for HTML, CSS, JavaScript, or other non-.NET files; verify those files by reading them instead.");
            }
            else if (validation.IsValid && IsToolDisabled(displayName, context))
            {
                validation = ToolCallValidation.Invalid(
                    "tool_disabled",
                    $"Tool '{displayName}' is not available in this configuration (disabled in Settings or excluded by Lite mode). No action was taken; use an available tool or tell the user which tool must be enabled.");
            }

            if (!validation.IsValid)
            {
                var rejected = ToolResult.Fail(
                    validation.ErrorCode ?? "invalid_tool_call",
                    validation.ErrorMessage ?? "The tool call was rejected.");
                RememberToolFailure(state.FailedToolCalls, displayName, call.ArgumentsJson, rejected);
                state.LastToolName = displayName;
                state.LastToolFailed = true;
                state.LastToolError = rejected.ErrorMessage;
                context.ToolInvocations.Add(new ToolInvocationRecord
                {
                    ToolCallId = call.Id,
                    ToolName = displayName,
                    ArgumentsJson = call.ArgumentsJson,
                    Result = rejected,
                    Elapsed = TimeSpan.Zero,
                    Iteration = iteration,
                });
                AppendToolMessage(context, call, displayName, rejected);
                Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.ToolCallRejected,
                    Iteration = iteration,
                    ToolCallId = call.Id,
                    ToolName = displayName,
                    ToolArguments = call.ArgumentsJson,
                    ToolResult = rejected,
                    Error = rejected.ErrorMessage,
                    IsError = true,
                });
                _logger.LogWarning(
                    "Agent {TaskId} iteration {Iteration}: tool call {ToolName} was rejected before execution: {Error}",
                    task.TaskId,
                    iteration,
                    displayName,
                    rejected.ErrorMessage);
                continue;
            }

            if (context.Hooks is { } toolHooks)
            {
                AgentHookOutcome hookOutcome;
                try
                {
                    hookOutcome = await toolHooks
                        .RunPreToolUseAsync(task.TaskId, context.SessionId, context.WorkspaceRoot, displayName, call.ArgumentsJson, token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "PreToolUse hook failed for {ToolName}; the tool call proceeds.", displayName);
                    hookOutcome = AgentHookOutcome.Allow();
                }

                if (!hookOutcome.Allowed)
                {
                    var reason = string.IsNullOrWhiteSpace(hookOutcome.Reason)
                        ? $"Blocked by a PreToolUse hook for '{displayName}'."
                        : hookOutcome.Reason!;
                    var blocked = ToolResult.Fail("hook_denied", reason);
                    RememberToolFailure(state.FailedToolCalls, displayName, call.ArgumentsJson, blocked);
                    state.LastToolName = displayName;
                    state.LastToolFailed = true;
                    state.LastToolError = blocked.ErrorMessage;
                    context.ToolInvocations.Add(new ToolInvocationRecord
                    {
                        ToolCallId = call.Id,
                        ToolName = displayName,
                        ArgumentsJson = call.ArgumentsJson,
                        Result = blocked,
                        Elapsed = TimeSpan.Zero,
                        Iteration = iteration,
                    });
                    AppendToolMessage(context, call, displayName, blocked);
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.HookTriggered,
                        Iteration = iteration,
                        ToolCallId = call.Id,
                        ToolName = displayName,
                        ToolArguments = call.ArgumentsJson,
                        ToolResult = blocked,
                        Text = $"PreToolUse hook blocked '{displayName}'.",
                        Error = reason,
                        IsError = true,
                    });
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.ToolCallRejected,
                        Iteration = iteration,
                        ToolCallId = call.Id,
                        ToolName = displayName,
                        ToolArguments = call.ArgumentsJson,
                        ToolResult = blocked,
                        Error = blocked.ErrorMessage,
                        IsError = true,
                    });
                    _logger.LogWarning(
                        "Agent {TaskId} iteration {Iteration}: PreToolUse hook blocked tool call {ToolName}: {Reason}",
                        task.TaskId,
                        iteration,
                        displayName,
                        reason);
                    continue;
                }
            }

            SetState(
                context,
                progress,
                AgentState.ExecutingTool,
                iteration,
                FormatIterationLabel(iteration, maxIterations, $"executing {displayName}."));
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.ToolExecutionStarted,
                Iteration = iteration,
                ToolCallId = call.Id,
                ToolName = displayName,
                ToolArguments = call.ArgumentsJson,
            });

            var stopwatch = Stopwatch.StartNew();
            var invocationContext = toolContext with
            {
                ReportSubagentProgress = message => Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.SubagentProgress, Iteration = iteration,
                    ToolCallId = call.Id, ToolName = displayName, Text = message,
                }),
                ReportOutputProgress = message => Emit(progress, new AgentEvent
                {
                    Kind = AgentEventKind.ToolOutput, Iteration = iteration,
                    ToolCallId = call.Id, ToolName = displayName, Text = message,
                }),
            };
            var result = await _toolDispatcher
                .DispatchAsync(call, invocationContext, token)
                .ConfigureAwait(false);
            stopwatch.Stop();

            if (result.Success && IsPostEditTool(displayName) && context.PostEditDiagnostics is { } diagnostics)
            {
                var diagnosticsNote = await CollectPostEditDiagnosticsAsync(context, diagnostics, call, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(diagnosticsNote))
                {
                    result = result with { Content = (result.Content ?? string.Empty) + diagnosticsNote };
                }
            }

            if (context.Hooks is { } postHooks)
            {
                try
                {
                    var feedback = await postHooks
                        .RunPostToolUseAsync(task.TaskId, context.SessionId, context.WorkspaceRoot, displayName, call.ArgumentsJson, result, token)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(feedback))
                    {
                        result = AppendHookFeedback(result, feedback!);
                        Emit(progress, new AgentEvent
                        {
                            Kind = AgentEventKind.HookTriggered,
                            Iteration = iteration,
                            ToolCallId = call.Id,
                            ToolName = displayName,
                            Text = $"PostToolUse hook added corrective feedback for '{displayName}'.",
                        });
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "PostToolUse hook failed for {ToolName}; ignoring its feedback.", displayName);
                }
            }

            state.ToolCallsExecuted++;
            state.LastToolName = displayName;
            state.LastToolFailed = !result.Success;
            state.LastToolError = result.ErrorMessage;
            context.ToolInvocations.Add(new ToolInvocationRecord
            {
                ToolCallId = call.Id,
                ToolName = displayName,
                ArgumentsJson = call.ArgumentsJson,
                Result = result,
                Elapsed = stopwatch.Elapsed,
                Iteration = iteration,
            });
            AppendToolMessage(context, call, displayName, result);
            Emit(progress, new AgentEvent
            {
                Kind = result.Success ? AgentEventKind.ToolExecutionCompleted : AgentEventKind.ToolExecutionFailed,
                Iteration = iteration,
                ToolCallId = call.Id,
                ToolName = displayName,
                ToolArguments = call.ArgumentsJson,
                ToolResult = result,
                Elapsed = stopwatch.Elapsed,
                Error = result.ErrorMessage,
                IsError = !result.Success,
            });
            _logger.LogInformation(
                "Agent {TaskId} iteration {Iteration}: tool {ToolName} finished. Success: {Success}; elapsed: {ElapsedMs} ms; summary: {Summary}",
                task.TaskId,
                iteration,
                displayName,
                result.Success,
                stopwatch.ElapsedMilliseconds,
                result.Summary);

            if (result.Success)
            {
                if (IsTaskPlanTool(displayName) && TaskPlanRules.TryParseSteps(call.ArgumentsJson, out var updatedPlan))
                {
                    state.PlanSteps.Clear();
                    state.PlanSteps.AddRange(updatedPlan);
                    _logger.LogInformation(
                        "Agent {TaskId} iteration {Iteration}: task plan updated ({Completed}/{Total} steps completed).",
                        task.TaskId,
                        iteration,
                        state.PlanSteps.Count(step => step.Status == "completed"),
                        state.PlanSteps.Count);
                    if (!string.IsNullOrWhiteSpace(result.Content))
                    {
                        Emit(progress, new AgentEvent
                        {
                            Kind = AgentEventKind.ProjectPlanUpdated,
                            Iteration = iteration,
                            Text = result.Content,
                        });
                    }
                }

                if (InvalidatesFailureMemory(displayName))
                {
                    state.FailedToolCalls.Clear();
                    state.InspectionCounts.Clear();
                }
                else if (RecordSuccessfulInspection(state.InspectionCounts, displayName, call.ArgumentsJson))
                {
                    repeatedInspectionDetected = true;
                }
            }
            else
            {
                RememberToolFailure(state.FailedToolCalls, displayName, call.ArgumentsJson, result);
            }
        }
        }

        if (repeatedInspectionDetected)
        {
            context.Messages.Add(new ChatMessage(ChatRole.User, RepeatedInspectionWarning));
        }

        if (repeatedFailedCallDetected)
        {
            context.Messages.Add(new ChatMessage(ChatRole.User, RepeatedFailedCallWarning));
        }

        if (planRequired)
        {
            var planSteering = state.PlanSteeringMessage;
            UpdatePlanSteering(context, ref planSteering, state.PlanSteps);
            state.PlanSteeringMessage = planSteering;
        }

        // The model must see the tool results before it can reason again.
    }

    private sealed class ToolTurnState
    {
        public int ToolCallsExecuted { get; set; }

        public string? LastToolName { get; set; }

        public bool LastToolFailed { get; set; }

        public string? LastToolError { get; set; }

        public Dictionary<string, int> InspectionCounts { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, FailedToolCallInfo> FailedToolCalls { get; } = new(StringComparer.Ordinal);

        public List<TaskPlanStep> PlanSteps { get; } = [];

        public ChatMessage? PlanSteeringMessage { get; set; }
    }

    /// <summary>
    /// Runs automatic build/test verification after .NET edits before a completion is accepted. Returns a failure error
    /// when verification cannot progress (three attempts or repeated failure without a repair).
    /// </summary>
    private async Task<AutomaticVerificationGateResult> EvaluateAutomaticVerificationAsync(
        AgentTask task,
        AgentExecutionContext context,
        IProgress<AgentEvent>? progress,
        int iteration,
        AgentPlanningDecision decision,
        IReadOnlyList<ToolDefinition> availableTools,
        ToolExecutionContext toolContext,
        AutomaticVerificationState state,
        int toolCallsExecuted,
        CancellationToken token)
    {
        var successfulEdits = context.ToolInvocations
            .Where(record => record.Result.Success && IsEditTool(record.ToolName))
            .ToArray();
        var editCount = successfulEdits.Length;
        var dotNetEditCount = successfulEdits.Count(TouchesDotNetFile);
        if (dotNetEditCount > 0 && editCount != state.CheckedEditCount)
        {
            if (state.VerificationAttempts >= 3)
            {
                return new AutomaticVerificationGateResult(
                    decision,
                    "Automatic verification failed after the maximum of three attempts.\n" + state.LastVerification?.Report,
                    toolCallsExecuted);
            }

            state.LastVerification = await AutomaticProjectVerification.RunAsync(
                _toolDispatcher, availableTools, toolContext, iteration, context.ToolInvocations, progress, token)
                .ConfigureAwait(false);
            toolCallsExecuted += state.LastVerification.Calls;
            state.CheckedEditCount = editCount;
            state.UnchangedRepairAttempts = 0;
            if (!state.LastVerification.Skipped)
            {
                state.VerificationAttempts++;
            }

            decision = AgentPlanningDecision.Continue(
                "Automatic build and test verification finished.",
                state.LastVerification.Skipped
                    ? state.LastVerification.Report + " Report this limitation in your final answer."
                    : state.LastVerification.Succeeded
                        ? "Automatic verification succeeded:\n" + state.LastVerification.Report +
                          "\nReport the actual verification results in your final answer."
                        : "Automatic verification failed:\n" + state.LastVerification.Report +
                          "\nFix the reported problem using file tools. Verification will run again after edits. Do not claim success.");
        }
        else if (editCount != state.CheckedEditCount)
        {
            // Only non-.NET files changed (for example HTML or CSS), so a .NET build or test run is not required.
            // Mark the edits checked so an older failed verification cannot surface again.
            state.CheckedEditCount = editCount;
            state.LastVerification = null;
            state.VerificationAttempts = 0;
            state.UnchangedRepairAttempts = 0;
        }
        else if (dotNetEditCount > 0 && state.LastVerification is { Skipped: false, Succeeded: false })
        {
            state.UnchangedRepairAttempts++;
            if (state.UnchangedRepairAttempts >= 2)
            {
                return new AutomaticVerificationGateResult(
                    decision,
                    "Automatic verification still fails and no repair was applied.\n" + state.LastVerification.Report,
                    toolCallsExecuted);
            }

            decision = AgentPlanningDecision.Continue(
                "Verification remains unresolved.",
                "The build or tests still fail. Apply a fix before finishing:\n" + state.LastVerification.Report);
        }

        return new AutomaticVerificationGateResult(decision, null, toolCallsExecuted);
    }

    /// <summary>Compacts the conversation when it approaches the model's context window.</summary>
    private async Task CompactContextIfNeededAsync(
        AgentTask task,
        AgentExecutionContext context,
        IProgress<AgentEvent>? progress,
        int iteration,
        ChatMessage currentRequest,
        int? contextWindowTokens,
        IReadOnlyList<ToolDefinition> availableTools,
        IReadOnlyList<ChatMessage> pinnedMessages,
        string currentProviderId,
        string currentModelId,
        List<ModelDescriptor> remainingFallbackModels,
        CancellationToken token)
    {
        var compactionOptions = BuildCompactionOptions(context, task, pinnedMessages);
        if (!ContextCompactor.NeedsCompaction(context.Messages, contextWindowTokens, availableTools, compactionOptions))
        {
            return;
        }

        if (context.Hooks is { } compactHooks)
        {
            try
            {
                var hookNote = await compactHooks
                    .RunPreCompactAsync(task.TaskId, context.SessionId, context.WorkspaceRoot, "automatic context compaction", token)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(hookNote))
                {
                    compactionOptions = compactionOptions with { HookNote = hookNote };
                    Emit(progress, new AgentEvent
                    {
                        Kind = AgentEventKind.HookTriggered,
                        Iteration = iteration,
                        Text = "PreCompact hook added notes to the compaction summary.",
                    });
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PreCompact hook failed for agent task {TaskId}; compacting without its notes.", task.TaskId);
            }
        }

        var summarizer = BuildSummarizer(context, currentProviderId, currentModelId, remainingFallbackModels);
        var compaction = await ContextCompactor.CompactAsync(
                context.Messages,
                currentRequest,
                contextWindowTokens,
                availableTools,
                compactionOptions,
                summarizer,
                token)
            .ConfigureAwait(false);
        if (!compaction.Compacted)
        {
            return;
        }

        _logger.LogInformation(
            "Agent {TaskId} compacted context from {Before} to {After} estimated tokens (removed {Removed} message(s), microcompacted {Microcompacted}, model summary: {ModelSummary}).",
            task.TaskId,
            compaction.BeforeTokens,
            compaction.AfterTokens,
            compaction.RemovedMessages,
            compaction.MicrocompactedMessages,
            compaction.UsedModelSummary);
        Emit(progress, new AgentEvent
        {
            Kind = AgentEventKind.ContextCompacted,
            Iteration = iteration,
            Text = FormatCompactionNote(compaction)
        });
    }

    /// <summary>
    /// Re-reads changed files from disk before a completion is accepted, deferring completion when verification fails
    /// or when the model has not yet reported the verified changes.
    /// </summary>
    private async Task<(AgentPlanningDecision Decision, bool ChangesReportRequested)> VerifyTaskChangesAsync(
        AgentTask task,
        AgentExecutionContext context,
        IProgress<AgentEvent>? progress,
        int iteration,
        AgentPlanningDecision decision,
        bool changesReportRequested,
        CancellationToken token)
    {
        ChangeVerificationResult verification;
        try
        {
            verification = await _changeVerifier!
                .VerifyTaskChangesAsync(context.WorkspaceRoot, task.TaskId, token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A broken verification step must never let an unverified change be reported as complete.
            verification = new ChangeVerificationResult
            {
                Outcome = ChangeVerificationOutcome.Failed,
                Failures = [$"The verification step failed: {ex.Message}"],
                Summary = $"Verification failed: {ex.Message}",
            };
        }

        if (verification.Outcome == ChangeVerificationOutcome.Verified)
        {
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.ChangesVerified,
                Iteration = iteration,
                Text = verification.Summary,
            });
            _logger.LogInformation(
                "Agent {TaskId} iteration {Iteration}: file changes verified: {Summary}",
                task.TaskId,
                iteration,
                verification.Summary);

            if (!changesReportRequested)
            {
                changesReportRequested = true;
                decision = AgentPlanningDecision.Continue(
                    "File changes were verified; the model must report them.",
                    $"MOSMOS re-read the changed file(s) from disk and verified them: {verification.Summary} " +
                    "Now give your final answer and explicitly report every file you created, modified, or deleted, " +
                    "summarizing what changed in each and stating that the verification succeeded. " +
                    "Do not call more tools unless something still needs fixing.");
            }
        }
        else if (verification.Outcome == ChangeVerificationOutcome.Failed)
        {
            var details = verification.Failures.Count > 0
                ? string.Join("; ", verification.Failures)
                : verification.Summary;
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.ChangeVerificationFailed,
                Iteration = iteration,
                Text = verification.Summary,
                Error = details,
                IsError = true,
            });
            _logger.LogWarning(
                "Agent {TaskId} iteration {Iteration}: file change verification failed: {Details}",
                task.TaskId,
                iteration,
                details);
            changesReportRequested = false;
            decision = AgentPlanningDecision.Continue(
                "File change verification failed.",
                $"Verification of your file changes failed: {details} " +
                "Re-read the affected file(s) with read_file and either fix the change or explain the conflict truthfully. " +
                "Do not claim that the change was applied successfully.");
        }

        return (decision, changesReportRequested);
    }

    private void BuildInitialMessages(AgentTask task, AgentExecutionContext context)
    {
        var systemPrompt = _planner.BuildSystemPrompt(task, context);
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            context.Messages.Add(new ChatMessage(ChatRole.System, systemPrompt));
        }

        if (task.History is { Count: > 0 })
        {
            foreach (var message in task.History)
            {
                // The planner owns the single system prompt for the run; prior system messages are not replayed.
                if (message is not null && message.Role != ChatRole.System)
                {
                    context.Messages.Add(message);
                }
            }
        }

        var request = string.IsNullOrWhiteSpace(task.ProjectContext)
            ? task.UserRequest
            : $"Project reference context (may be incomplete):\n{task.ProjectContext}\n\nUser request:\n{task.UserRequest}";
        context.Messages.Add(new ChatMessage(ChatRole.User, request)
        {
            Images = task.Images is { Count: > 0 } ? task.Images.ToArray() : null,
        });
    }

    private static IReadOnlyList<ToolDefinition> FilterToolsForRun(IReadOnlyList<ToolDefinition> tools, AgentExecutionContext context)
    {
        IEnumerable<ToolDefinition> filtered = tools;
        var changed = false;
        if (context.DisabledTools is { Count: > 0 } patterns)
        {
            filtered = filtered.Where(tool => !patterns.Any(pattern => PermissionGlob.IsMatch(pattern, tool.Name)));
            changed = true;
        }

        if (context.LiteMode && !context.GeneralChat)
        {
            var liteTools = AppSettingsDefaults.LiteModeToolNames;
            filtered = filtered.Where(tool => liteTools.Any(name => string.Equals(name, tool.Name, StringComparison.OrdinalIgnoreCase)));
            changed = true;
        }

        if (!context.GeneralChat && !context.WorkspaceHasDotNetProject)
        {
            filtered = filtered.Where(tool => !IsDotNetBuildTool(tool.Name));
            changed = true;
        }

        return changed ? filtered.ToArray() : tools;
    }

    private static bool IsDotNetBuildTool(string? name)
    {
        var trimmed = name?.Trim();
        return string.Equals(trimmed, "build_project", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "run_tests", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsToolDisabled(string displayName, AgentExecutionContext context)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return false;
        }

        if (context.DisabledTools is { Count: > 0 } patterns
            && patterns.Any(pattern => PermissionGlob.IsMatch(pattern, displayName)))
        {
            return true;
        }

        return context.LiteMode
            && !context.GeneralChat
            && !AppSettingsDefaults.LiteModeToolNames.Any(name => string.Equals(name, displayName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPostEditTool(string? name) => name?.Trim() is
        "create_file" or "write_file" or "edit_file" or "replace_text" or "apply_patch";

    private static bool IsEditTool(string? name) =>
        IsPostEditTool(name) || string.Equals(name?.Trim(), "delete_file", StringComparison.OrdinalIgnoreCase);

    private static bool TouchesDotNetFile(ToolInvocationRecord record)
    {
        try
        {
            using var document = JsonDocument.Parse(record.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("path", out var path)
                && path.ValueKind == JsonValueKind.String
                && DotNetWorkspace.IsDotNetSourceOrProjectFile(path.GetString()))
            {
                return true;
            }

            if (root.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
            {
                foreach (var edit in edits.EnumerateArray())
                {
                    if (edit.ValueKind == JsonValueKind.Object
                        && edit.TryGetProperty("path", out var editPath)
                        && editPath.ValueKind == JsonValueKind.String
                        && DotNetWorkspace.IsDotNetSourceOrProjectFile(editPath.GetString()))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsTaskPlanTool(string? name) =>
        string.Equals(name?.Trim(), "update_task_plan", StringComparison.OrdinalIgnoreCase);

    private static void RemovePendingContinuationPrompt(
        AgentExecutionContext context,
        ref ChatMessage? pendingContinuationPrompt,
        ref string? lastContinuationPrompt)
    {
        if (pendingContinuationPrompt is not null)
        {
            context.Messages.Remove(pendingContinuationPrompt);
            pendingContinuationPrompt = null;
        }

        lastContinuationPrompt = null;
    }

    /// <summary>
    /// True when the model only parrots the synthetic continuation prompt (one or more times, ignoring whitespace).
    /// Such an answer is not progress and must not be stored as assistant history or accepted as a final response.
    /// </summary>
    private static bool IsContinuationPromptEcho(string? assistantText, string? continuationPrompt)
    {
        if (string.IsNullOrWhiteSpace(assistantText) || string.IsNullOrWhiteSpace(continuationPrompt))
        {
            return false;
        }

        var text = CompactWhitespace(assistantText);
        var prompt = CompactWhitespace(continuationPrompt);
        if (prompt.Length < 24 || text.Length < prompt.Length)
        {
            return false;
        }

        if (text.Length == prompt.Length)
        {
            return string.Equals(text, prompt, StringComparison.Ordinal);
        }

        if (text.Length < prompt.Length * 2)
        {
            return false;
        }

        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != prompt[index % prompt.Length])
            {
                return false;
            }
        }

        return true;
    }

    private static string CompactWhitespace(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (!char.IsWhiteSpace(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static string BuildPlanGateFollowUp(IReadOnlyList<TaskPlanStep> steps)
    {
        if (!TaskPlanRules.IsRealPlan(steps))
        {
            return $"You have not created a todo list for this task yet. Call update_task_plan now with {TaskPlanRules.MinimumSteps} to {TaskPlanRules.MaximumSteps} concrete steps: exactly one step in_progress and the rest pending. Then do the steps one by one, updating the todo list after each step, before giving your final answer.";
        }

        var remaining = new List<string>();
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index].Status != "completed")
            {
                remaining.Add($"{index + 1}. {steps[index].Text} ({steps[index].Status})");
            }
        }

        return "Your todo list still has unfinished steps:\n" + string.Join("\n", remaining) +
            "\nFinish the current in_progress step first, then call update_task_plan to mark it completed and set the next pending step to in_progress. " +
            "If a remaining step is no longer needed, remove it from the list with update_task_plan. " +
            "Give your final answer only after every step is completed.";
    }

    private static void UpdatePlanSteering(AgentExecutionContext context, ref ChatMessage? steeringMessage, IReadOnlyList<TaskPlanStep> steps)
    {
        if (steeringMessage is not null && context.Messages.Contains(steeringMessage))
        {
            context.Messages.Remove(steeringMessage);
        }

        steeringMessage = null;
        string? text = null;
        if (!TaskPlanRules.IsRealPlan(steps))
        {
            text = $"TODO LIST REQUIRED: before editing files or running commands, call update_task_plan with {TaskPlanRules.MinimumSteps} to {TaskPlanRules.MaximumSteps} concrete steps (exactly one step in_progress and the rest pending). Read-only inspection first is allowed.";
        }
        else if (!TaskPlanRules.IsFinished(steps))
        {
            var currentIndex = -1;
            for (var index = 0; index < steps.Count; index++)
            {
                if (steps[index].Status == "in_progress")
                {
                    currentIndex = index;
                    break;
                }
            }

            if (currentIndex < 0)
            {
                for (var index = 0; index < steps.Count; index++)
                {
                    if (steps[index].Status != "completed")
                    {
                        currentIndex = index;
                        break;
                    }
                }
            }

            if (currentIndex >= 0)
            {
                var completed = steps.Count(step => step.Status == "completed");
                text = $"Todo progress: {completed}/{steps.Count} steps completed. Work only on step {currentIndex + 1} of {steps.Count} now: \"{steps[currentIndex].Text}\". " +
                    "When this step is done, call update_task_plan to mark it completed and set the next pending step to in_progress. Do not give the final answer while any step remains unfinished.";
            }
        }

        if (text is null)
        {
            return;
        }

        steeringMessage = new ChatMessage(ChatRole.User, text);
        context.Messages.Add(steeringMessage);
    }

    private static CompactionOptions BuildCompactionOptions(
        AgentExecutionContext context, AgentTask task, IReadOnlyList<ChatMessage> pinnedMessages)
    {
        var triggerPercent = Math.Clamp(
            context.CompactionTriggerPercent ?? AppSettingsDefaults.DefaultCompactionTriggerPercent,
            AppSettingsDefaults.MinimumCompactionTriggerPercent,
            AppSettingsDefaults.MaximumCompactionTriggerPercent);
        var targetPercent = Math.Clamp(
            context.CompactionTargetPercent ?? AppSettingsDefaults.DefaultCompactionTargetPercent,
            AppSettingsDefaults.MinimumCompactionTargetPercent,
            AppSettingsDefaults.MaximumCompactionTargetPercent);
        var rehydration = ContextCompactor.BuildRehydration(
            ExtractRecentFiles(context.ToolInvocations),
            task.RepositoryInstructions,
            task.ProjectContext,
            task.Skills.Select(skill => skill.Name));
        return new CompactionOptions
        {
            TriggerFraction = triggerPercent / 100.0,
            TargetFraction = targetPercent / 100.0,
            MicrocompactEnabled = context.CompactionMicrocompactEnabled,
            ModelSummary = context.CompactionModelSummaries,
            PinnedMessages = pinnedMessages.Count > 0 ? pinnedMessages : null,
            RehydrationText = string.IsNullOrWhiteSpace(rehydration) ? null : rehydration,
        };
    }

    private static List<string> ExtractRecentFiles(IEnumerable<ToolInvocationRecord> invocations)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in invocations)
        {
            if (!record.Result.Success)
            {
                continue;
            }

            if (record.ToolName is not ("create_file" or "write_file" or "edit_file" or "replace_text" or "apply_patch" or "read_file" or "search_files"))
            {
                continue;
            }

            foreach (var path in ExtractPaths(record.ArgumentsJson))
            {
                if (seen.Add(path))
                {
                    files.Add(path);
                }
            }
        }

        return files.TakeLast(8).ToList();
    }

    private static List<string> ExtractPaths(string? argumentsJson)
    {
        var paths = new List<string>();
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return paths;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException)
        {
            return paths;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return paths;
            }

            AddPath(root, "path", paths);
            AddPath(root, "file_path", paths);
            if (root.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
            {
                foreach (var edit in edits.EnumerateArray())
                {
                    if (edit.ValueKind == JsonValueKind.Object)
                    {
                        AddPath(edit, "path", paths);
                        AddPath(edit, "file_path", paths);
                    }
                }
            }
        }

        return paths;

        static void AddPath(JsonElement element, string propertyName, List<string> target)
        {
            if (element.TryGetProperty(propertyName, out var value)
                && value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(value.GetString()))
            {
                target.Add(value.GetString()!.Trim());
            }
        }
    }

    private Func<string, CancellationToken, Task<string?>>? BuildSummarizer(
        AgentExecutionContext context,
        string currentProviderId,
        string currentModelId,
        IReadOnlyList<ModelDescriptor> fallbackModels)
    {
        if (!context.CompactionModelSummaries)
        {
            return null;
        }

        var providerId = string.IsNullOrWhiteSpace(context.CompactionProviderId) ? currentProviderId : context.CompactionProviderId!;
        var modelId = string.IsNullOrWhiteSpace(context.CompactionModelId) ? currentModelId : context.CompactionModelId!;
        var candidates = fallbackModels
            .Where(model => !SameModel(model.ProviderId, model.ModelId, providerId, modelId))
            .ToArray();
        return async (prompt, cancellationToken) =>
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                var request = new ChatRequest
                {
                    ModelId = modelId,
                    Temperature = 0,
                    FallbackModels = candidates.Length > 0 ? candidates : null,
                    Messages =
                    [
                        new ChatMessage(ChatRole.System, ContextCompactor.SummarizationSystemPrompt),
                        new ChatMessage(ChatRole.User, prompt),
                    ],
                };
                var builder = new StringBuilder();
                await foreach (var streamEvent in _chatService
                    .StreamAsync(providerId, request, timeoutCts.Token)
                    .WithCancellation(timeoutCts.Token)
                    .ConfigureAwait(false))
                {
                    if (streamEvent.Kind == ChatStreamEventKind.TextDelta && !string.IsNullOrEmpty(streamEvent.TextDelta))
                    {
                        builder.Append(streamEvent.TextDelta);
                    }
                }

                var text = builder.ToString().Trim();
                return text.Length > 0 ? text : null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Compaction summary request timed out after 45 seconds; using the extractive summary.");
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Compaction summary request failed; using the extractive summary.");
                return null;
            }
        };
    }

    private static string FormatCompactionNote(ContextCompactionResult compaction)
    {
        var note = $"Context compacted from ~{compaction.BeforeTokens:N0} to ~{compaction.AfterTokens:N0} tokens.";
        if (compaction.RemovedMessages == 0 && compaction.MicrocompactedMessages > 0)
        {
            return note + $" Replaced {compaction.MicrocompactedMessages} old tool result(s) with short summaries; recent tool results were kept verbatim.";
        }

        note += compaction.UsedModelSummary
            ? " The earlier conversation was summarized by the model."
            : " The earlier conversation was summarized with a structured extractive summary.";
        if (compaction.MicrocompactedMessages > 0)
        {
            note += $" {compaction.MicrocompactedMessages} old tool result(s) were shortened too.";
        }

        return note + " Older details are compressed, so quality may degrade for very old details; re-read files or re-run tools if something seems missing.";
    }

    private static async Task<string?> CollectPostEditDiagnosticsAsync(
        AgentExecutionContext context,
        Func<string, CancellationToken, Task<string?>> diagnostics,
        ToolCall call,
        CancellationToken token)
    {
        var paths = ExtractPaths(call.ArgumentsJson).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
        if (paths.Count == 0)
        {
            return null;
        }

        var sections = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                var text = await diagnostics(path, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    sections.Add(text!.Trim());
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Diagnostics are best-effort; the edit already succeeded.
            }
        }

        if (sections.Count == 0)
        {
            return null;
        }

        var combined = "\n\nPost-edit C# diagnostics (best-effort; build_project is authoritative):\n" + string.Join("\n", sections);
        return combined.Length <= 2000 ? combined : combined[..2000] + "\n[diagnostics truncated]";
    }

    private static ToolResult AppendHookFeedback(ToolResult result, string feedback)
    {
        var note = "\n\n[Feedback from a PostToolUse hook — corrective guidance for this tool call:]\n" + feedback;
        return result.Success
            ? result with { Content = (result.Content ?? string.Empty) + note }
            : result with { ErrorMessage = (result.ErrorMessage ?? string.Empty) + note };
    }

    private static bool IsParallelSafeTool(string? name) => name?.Trim() is
        "list_files" or "get_project_structure" or "read_file" or "get_file_info" or "search_files";

    private static bool IsInspectionTool(string? name) => name?.Trim() is
        "list_files" or "get_project_structure" or "read_file" or "get_file_info" or "search_files";

    private static bool InvalidatesFailureMemory(string? name) => name?.Trim() is
        "create_file" or "write_file" or "edit_file" or "replace_text" or "apply_patch" or "delete_file" or "build_project" or "update_task_plan";

    private static string ToolCallSignature(string displayName, string? argumentsJson) =>
        $"{displayName.Trim().ToLowerInvariant()}\u001f{argumentsJson?.Trim() ?? string.Empty}";

    private static bool RecordSuccessfulInspection(
        Dictionary<string, int> inspectionCounts,
        string displayName,
        string? argumentsJson)
    {
        if (!IsInspectionTool(displayName))
        {
            return false;
        }

        var signature = ToolCallSignature(displayName, argumentsJson);
        inspectionCounts.TryGetValue(signature, out var count);
        count++;
        inspectionCounts[signature] = count;
        return count >= 2;
    }

    private static void RememberToolFailure(
        Dictionary<string, FailedToolCallInfo> failedToolCalls,
        string displayName,
        string? argumentsJson,
        ToolResult result)
    {
        var signature = ToolCallSignature(displayName, argumentsJson);
        var blockedRepeats = failedToolCalls.TryGetValue(signature, out var existing) ? existing.BlockedRepeats : 0;
        failedToolCalls[signature] = new FailedToolCallInfo(
            result.ErrorCode ?? "tool_error",
            SummarizeToolError(result),
            blockedRepeats);
    }

    private static ToolResult CreateRepeatedFailureResult(string displayName, FailedToolCallInfo previousFailure)
    {
        var code = string.IsNullOrWhiteSpace(previousFailure.ErrorCode) ? string.Empty : $" ({previousFailure.ErrorCode})";
        var detail = string.IsNullOrWhiteSpace(previousFailure.ErrorSummary)
            ? "it failed."
            : $"it failed{code}: {previousFailure.ErrorSummary}";
        var repeatNote = previousFailure.BlockedRepeats > 0
            ? $" You have now repeated this same failing call {previousFailure.BlockedRepeats + 1} times without changing it."
            : string.Empty;
        return ToolResult.Fail(
            "repeated_failed_tool_call",
            $"The identical '{displayName}' call was already made and {detail}{repeatNote} " +
            "It was not executed again. Read the earlier error and change the arguments or approach; do not repeat the same failing call unchanged.");
    }

    private static string SummarizeToolError(ToolResult result)
    {
        var text = result.ErrorMessage ?? result.Content;
        if (string.IsNullOrWhiteSpace(text))
        {
            return "The tool call failed.";
        }

        var collapsed = string.Join(" ", text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return collapsed.Length <= 240 ? collapsed : collapsed[..240] + "…";
    }

    private sealed record FailedToolCallInfo(string ErrorCode, string ErrorSummary, int BlockedRepeats);

    private sealed class AutomaticVerificationState
    {
        public int CheckedEditCount { get; set; } = -1;

        public int VerificationAttempts { get; set; }

        public int UnchangedRepairAttempts { get; set; }

        public AutomaticVerificationResult? LastVerification { get; set; }
    }

    private sealed record AutomaticVerificationGateResult(
        AgentPlanningDecision Decision,
        string? FailureError,
        int ToolCallsExecuted);

    private sealed record ParallelToolOutcome(
        ToolCall Call,
        string DisplayName,
        ToolResult? Result,
        TimeSpan Elapsed,
        Exception? Exception,
        bool WasRepeatedFailure = false);

    private static void AppendToolMessage(AgentExecutionContext context, ToolCall call, string displayName, ToolResult result)
    {
        var content = result.Success
            ? result.Content
            : $"Error ({result.ErrorCode ?? "tool_error"}): {result.ErrorMessage}";
        if (string.IsNullOrEmpty(content))
        {
            content = result.Success ? "(the tool returned no output)" : "The tool call failed.";
        }

        var limit = Math.Max(1, context.MaxToolResultCharacters);
        if (content.Length > limit)
        {
            content = string.Concat(content.AsSpan(0, limit), $"\n[truncated: the tool result exceeded {limit} characters]");
        }

        context.Messages.Add(new ChatMessage(ChatRole.Tool, content)
        {
            ToolCallId = call.Id,
            ToolName = displayName,
        });

        if (result.Success && result.Images is { Count: > 0 } images)
        {
            // Tool-result messages cannot carry images on every provider protocol, so tool images travel as a
            // follow-up user message tagged with the tool name; PrepareToolImages keeps the request within limits.
            context.Messages.Add(new ChatMessage(ChatRole.User, $"Images returned by tool '{displayName}':")
            {
                Images = images,
                ToolName = displayName,
            });
        }
    }

    /// <summary>
    /// Keeps tool-produced images within provider limits and drops them when the selected model has no vision input,
    /// leaving a text note so the model can rely on the saved path or another inspection tool instead.
    /// </summary>
    private void PrepareToolImages(AgentExecutionContext context, string providerId, string modelId, ChatMessage currentRequest)
    {
        var supportsImages = _chatService.SupportsImages(providerId, modelId);
        var budget = ImageAttachmentRules.MaximumImagesPerRequest;
        var total = 0;
        foreach (var message in context.Messages)
        {
            total += message.Images?.Count ?? 0;
        }

        for (var i = 0; i < context.Messages.Count; i++)
        {
            var message = context.Messages[i];
            if (!IsToolImageMessage(message))
            {
                continue;
            }

            if (!supportsImages)
            {
                total -= message.Images!.Count;
                context.Messages[i] = message with
                {
                    Images = null,
                    Content = message.Content +
                        "\n[The current model does not accept image input, so this image was not attached. Use the saved file path from the tool result or call get_ui_tree for a text view of the screen.]",
                };
                continue;
            }

            if (total <= budget || ReferenceEquals(message, currentRequest))
            {
                continue;
            }

            total -= message.Images!.Count;
            context.Messages[i] = message with
            {
                Images = null,
                Content = message.Content +
                    "\n[An earlier image was omitted to stay within the per-request image limit; the saved file path in the tool result is still available.]",
            };
        }
    }

    private static bool IsToolImageMessage(ChatMessage message) =>
        message.Role == ChatRole.User && message.ToolName is not null && message.Images is { Count: > 0 };

    private static string FormatIterationLabel(int iteration, int maxIterations, string? suffix = null)
    {
        var label = maxIterations > 0 ? $"Iteration {iteration} of {maxIterations}" : $"Iteration {iteration}";
        return string.IsNullOrEmpty(suffix) ? label : $"{label}: {suffix}";
    }

    // A zero-quota model can never recover by waiting (ChatService already tried the fallbacks), so do not spin on it.
    private static bool ShouldRetryModelTurn(ProviderException exception) =>
        !exception.IsZeroQuota
        && (exception.IsTransient
            || exception.RetryAfter is not null
            || exception.IsDailyQuota
            || ProviderException.IsRetryableStatus(exception.StatusCode));

    private static TimeSpan ComputeModelRetryDelay(ProviderException exception, int consecutiveRetries)
    {
        if (exception.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
        {
            var seconds = Math.Min(300, Math.Max(2, retryAfter.TotalSeconds + 1));
            return TimeSpan.FromSeconds(seconds);
        }

        return TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, Math.Min(consecutiveRetries - 1, 4))));
    }

    private static string ShortModelError(string message)
    {
        var firstLine = message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? message;
        return firstLine.Length <= 100 ? firstLine.TrimEnd('{', ' ') : firstLine[..100];
    }

    private static bool SameModel(string providerA, string modelA, string providerB, string modelB) =>
        string.Equals(providerA, providerB, StringComparison.OrdinalIgnoreCase)
        && string.Equals(modelA, modelB, StringComparison.OrdinalIgnoreCase);

    private static void SetState(AgentExecutionContext context, IProgress<AgentEvent>? progress, AgentState state, int iteration, string? message)
    {
        context.State = state;
        Emit(progress, new AgentEvent
        {
            Kind = AgentEventKind.StateChanged,
            State = state,
            Iteration = iteration,
            Text = message,
        });
    }

    private void RecordPromptRate(string key, double tokensPerSecond)
    {
        if (double.IsNaN(tokensPerSecond) || double.IsInfinity(tokensPerSecond) || tokensPerSecond <= 0)
        {
            return;
        }

        var clamped = Math.Clamp(tokensPerSecond, 1.0, 20_000.0);
        _promptRates.AddOrUpdate(key, clamped, (_, existing) => (existing + clamped) / 2.0);
    }

    private static void Emit(IProgress<AgentEvent>? progress, AgentEvent agentEvent) => progress?.Report(agentEvent);
}
