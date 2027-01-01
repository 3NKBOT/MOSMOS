using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MOSMOS.Context;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Catalog;
using MOSMOS.Core.Localization;
using MOSMOS.Core.Commands;
using MOSMOS.Core.Services;
using MOSMOS.Core.Skills;
using MOSMOS.Core.Text;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Changes;
using MOSMOS.Tools.Editing;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>
/// Agent task orchestration, live agent events and file-change review for the main window.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private async Task SendAsync()
    {
        // Re-entry while a turn that has not started its agent yet (trust prompt / mention
        // resolution below) is in flight must not start a second concurrent turn. Steering a
        // genuinely running agent remains allowed and goes through SteerRunningAgent.
        if (IsSending)
        {
            if (_activeAgentContext is not null)
            {
                SteerRunningAgent();
            }

            return;
        }

        var text = InputText.Trim();
        var slash = SlashCommandParser.Parse(text);
        if (slash.IsSlashCommand)
        {
            // Slash commands keep their own idle checks (EnsureSlashIdle) and are not agent turns.
            await ExecuteSlashCommandAsync(slash);
            return;
        }

        if (text.Length == 0 && IncludedImages.Count == 0)
        {
            return;
        }

        var planMode = IsPlanMode;
        if (!TryResolveRequestModel(text, planMode, out var model, out var currentSettings))
        {
            return;
        }

        // Claim the turn synchronously, before the first await below (workspace trust save and
        // mention resolution), so Retry/Edit/Clear/etc. stay disabled for the whole preparation
        // phase instead of only once RunAgentTaskAsync starts. The finally resets every
        // early-return path; RunAgentTaskAsync also resets it when the agent finishes.
        IsSending = true;
        try
        {
            if (HasWorkspace && !planMode && !IsWorkspaceTrusted)
            {
                var trustChoice = PromptWorkspaceTrust();
                if (trustChoice == System.Windows.MessageBoxResult.Cancel)
                {
                    return;
                }

                if (trustChoice == System.Windows.MessageBoxResult.Yes)
                {
                    if (!await SetWorkspaceTrustAsync(true))
                    {
                        return;
                    }
                }
                else
                {
                    planMode = true;
                }
            }

            IncludedFilesNotice = string.Empty;
            if (text.Length == 0)
            {
                text = "Please analyze the attached image(s).";
            }

            string? mentionContext = null;
            if (HasWorkspace)
            {
                mentionContext = await ResolveMentionsAsync(text, _workspacePath!);
            }

            var includedFiles = IncludedFiles.ToArray();
            var includedImages = IncludedImages.ToArray();
            var imageAttachments = includedImages.Select(image => image.Attachment).ToArray();
            var includedPaths = includedFiles.Select(file => file.RelativePath)
                .Concat(includedImages.Select(image => image.RelativePath))
                .ToArray();
            var modelText = BuildPromptWithIncludedFiles(text, includedFiles);
            if (!string.IsNullOrWhiteSpace(mentionContext))
            {
                modelText = modelText.TrimEnd() + "\n\n" + mentionContext;
            }

            InputText = string.Empty;
            if (includedFiles.Length > 0)
            {
                IncludedFiles.Clear();
            }
            if (includedImages.Length > 0)
            {
                IncludedImages.Clear();
            }

            await ExecuteUserTurnAsync(text, modelText, includedPaths, imageAttachments, model, currentSettings, planMode);
        }
        finally
        {
            IsSending = false;
        }
    }

    private void SteerRunningAgent()
    {
        var context = _activeAgentContext;
        if (context is null)
        {
            return;
        }

        var steeringText = InputText.Trim();
        if (steeringText.Length == 0)
        {
            return;
        }

        if (IncludedFiles.Count > 0 || IncludedImages.Count > 0)
        {
            SetStatus("Wait for the agent to finish before sending attachments, or remove them to steer now.", isError: true);
            return;
        }

        if (!context.EnqueueSteering(steeringText))
        {
            return;
        }

        InputText = string.Empty;
        _activeAssistant?.AddSteering(steeringText);
        RequestChatScroll();
        SetStatus($"Steering queued — applied before the agent's next model request: \"{steeringText}\"", isError: false);
        _logger.LogInformation("Queued steering for the running agent: {Steering}", steeringText);
    }

    private async Task ExecuteUserTurnAsync(
        string displayText,
        string modelText,
        IReadOnlyList<string> includedPaths,
        IReadOnlyList<ImageAttachment> imageAttachments,
        ModelDescriptor model,
        AppSettings currentSettings,
        bool planMode)
    {
        ResetTokenUsage();
        ContextCompactionNote = string.Empty;

        RebuildModelHistory();
        var userMessage = new ChatMessage(ChatRole.User, modelText)
        {
            Images = imageAttachments.Count > 0 ? imageAttachments : null,
        };
        var userViewModel = new ChatMessageViewModel(ChatRole.User, displayText, DateTimeOffset.Now.ToString("HH:mm"))
        {
            ContextContent = modelText,
            IncludedFiles = includedPaths,
            PlanMode = planMode,
        };
        userViewModel.SetImages(imageAttachments);
        Messages.Add(userViewModel);

        var assistantViewModel = new ChatMessageViewModel(
            ChatRole.Assistant,
            string.Empty,
            $"{model.ModelId} · generating…",
            isStreaming: true);
        Messages.Add(assistantViewModel);
        _activeAssistant = assistantViewModel;
        _activeRequestModel = model;
        RequestChatScroll();

        await RunAgentTaskAsync(modelText, model, userMessage, assistantViewModel, currentSettings, planMode);
    }

    private async Task RunAgentTaskAsync(
        string text,
        ModelDescriptor model,
        ChatMessage userMessage,
        ChatMessageViewModel assistantViewModel,
        AppSettings currentSettings,
        bool planMode)
    {
        var generalChat = !HasWorkspace;
        var workspace = _workspacePath ?? _paths.GetGeneralChatWorkspace(_activeConversationId);
        if (generalChat)
        {
            Directory.CreateDirectory(workspace);
        }

        var taskId = Guid.NewGuid().ToString("N");
        var context = new AgentExecutionContext
        {
            TaskId = taskId,
            WorkspaceRoot = workspace,
            SessionId = _activeConversationId,
            GeneralChat = generalChat,
            AllowOutsideWorkspace = generalChat,
            AutoVerifyBuildAndTests = !generalChat,
            PlanOnly = planMode,
            MaxIterations = MaxIterations,
            MaxTotalTokens = MaxTotalTokens,
            ContextWindowTokens = ResolveContextCapacity(model),
            FallbackModels = BuildFallbackModels(model, currentSettings, hasImages: userMessage.Images is { Count: > 0 }),
            ApprovalHandler = RequestToolApprovalAsync,
            UserQuestionHandler = RequestUserAnswerAsync,
            PermissionPolicy = ToolPermissionPolicy.FromSettings(
                _settingsService.Current,
                readOnly: planMode,
                workspaceTrusted: generalChat || IsWorkspaceTrusted,
                requireTrustedWorkspace: true),
            DisabledTools = currentSettings.DisabledTools.Count > 0 ? currentSettings.DisabledTools : null,
            LiteMode = currentSettings.LiteMode,
            CompactionTriggerPercent = currentSettings.CompactionTriggerPercent,
            CompactionTargetPercent = currentSettings.CompactionTargetPercent,
            CompactionMicrocompactEnabled = currentSettings.CompactionMicrocompactEnabled,
            CompactionModelSummaries = currentSettings.CompactionModelSummaries,
            CompactionProviderId = string.IsNullOrWhiteSpace(currentSettings.UtilityProviderId) ? null : currentSettings.UtilityProviderId,
            CompactionModelId = string.IsNullOrWhiteSpace(currentSettings.UtilityModelId) ? null : currentSettings.UtilityModelId,
            Hooks = LoadHooks(workspace, generalChat),
            PostEditDiagnostics = generalChat ? null : GetPostEditDiagnosticsAsync,
            AcquireCommandCancellationToken = () =>
            {
                _activeCommandCts?.Dispose();
                _activeCommandCts = new CancellationTokenSource();
                return _activeCommandCts.Token;
            },
        };
        var task = new AgentTask
        {
            TaskId = taskId,
            UserRequest = text,
            ProviderId = model.ProviderId,
            ModelId = model.ModelId,
            SystemPrompt = currentSettings.SystemPrompt,
            Temperature = currentSettings.Temperature,
            History = _history.ToArray(),
            Skills = SelectedSkills,
            Images = userMessage.Images ?? [],
        };

        _activeAssistant = assistantViewModel;
        _activeAssistantFooter = assistantViewModel.Footer;
        _lastFilePath = string.Empty;
        DiscardSpeculativeFileActivity();
        _reasoningWindow.Clear();
        ClearProjectPlan();
        assistantViewModel.SetLoader(
            AgentOperation.Planning,
            planMode ? "Preparing a read-only plan" : generalChat ? "Preparing general chat" : "Preparing the task");
        IterationCount = 0;
        AgentStep = planMode ? "Starting plan mode…" : generalChat ? "Starting general chat…" : "Starting build mode…";

        var progress = new DispatcherProgress<AgentEvent>(
            System.Windows.Threading.Dispatcher.CurrentDispatcher, OnAgentEvent, AgentEventCoalescer.Coalesce);

        _sendCts?.Dispose();
        _sendCts = new CancellationTokenSource();
        var cancellationToken = _sendCts.Token;

        _activeAgentContext = context;
        _activePlanMode = planMode;
        IsSending = true;
        SetStatus(
            planMode
                ? (generalChat ? "Plan mode: drafting a read-only plan…" : $"Plan mode: drafting a read-only plan for {WorkspaceName}…")
                : generalChat
                    ? "General chat running with tools…"
                    : $"Build mode: running on {WorkspaceName}…",
            isError: false);
        _logger.LogInformation(
            "Starting agent task {TaskId} on {WorkspaceRoot} with {ProviderId}/{ModelId}, planMode={PlanMode}, generalChat={GeneralChat}, and {HistoryCount} history message(s).",
            taskId,
            workspace,
            model.ProviderId,
            model.ModelId,
            planMode,
            generalChat,
            task.History.Count);

        var stopwatch = Stopwatch.StartNew();

        try
        {
            var result = await _agent.RunAsync(task, context, progress, cancellationToken);
            // Apply every queued progress event before the final result so streamed text is never overwritten
            // or appended after the completed message state.
            await progress.FlushAsync();
            stopwatch.Stop();
            assistantViewModel.IsStreaming = false;
            ApplyAgentResult(result, model, assistantViewModel, userMessage, stopwatch.Elapsed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await progress.FlushAsync();
            stopwatch.Stop();
            assistantViewModel.IsStreaming = false;
            ApplyAgentResult(
                AgentRunResult.Cancelled(taskId, IterationCount, 0, assistantViewModel.Content),
                model,
                assistantViewModel,
                userMessage,
                stopwatch.Elapsed);
        }
        catch (Exception ex)
        {
            await progress.FlushAsync();
            stopwatch.Stop();
            assistantViewModel.IsStreaming = false;
            _logger.LogError(ex, "Agent task {TaskId} failed outside the orchestrator.", taskId);
            ApplyAgentResult(
                AgentRunResult.Failed(
                    taskId,
                    AgentState.Failed,
                    $"Agent execution failed: {ex.Message}",
                    IterationCount,
                    0,
                    assistantViewModel.Content),
                model,
                assistantViewModel,
                userMessage,
                stopwatch.Elapsed);
        }
        finally
        {
            await progress.FlushAsync();
            stopwatch.Stop();
            assistantViewModel.IsStreaming = false;
            assistantViewModel.CompleteThinking();
            assistantViewModel.WorkSummary = SummarizeWork(context.ToolInvocations);
            LoadTaskChanges(workspace, taskId, assistantViewModel);
            _activeAssistant = null;
            _activeAssistantFooter = string.Empty;
            _activeAgentContext = null;
            _activeRequestModel = null;
            _activePlanMode = false;
            IsSending = false;
            _sendCts?.Dispose();
            _sendCts = null;
            RaiseCommandStates();
            RefreshModelsAfterRunIfRequested();
            PersistActiveConversation();
            RequestChatScroll();
        }
    }

    private void OnAgentEvent(AgentEvent agentEvent)
    {
        if (_disposed)
        {
            return;
        }

        switch (agentEvent.Kind)
        {
            case AgentEventKind.ContextCompacted:
                ContextCompactionNote = agentEvent.Text ?? "Context compacted.";
                break;
            case AgentEventKind.HookTriggered:
                AgentStep = agentEvent.Text ?? "Lifecycle hook ran.";
                if (agentEvent.Iteration > 0 && !string.IsNullOrWhiteSpace(agentEvent.ToolName) && _activeAssistant is not null)
                {
                    _logger.LogInformation(
                        "Lifecycle hook ran for {ToolName} ({ToolCallId}): {Text}",
                        agentEvent.ToolName,
                        agentEvent.ToolCallId,
                        agentEvent.Text);
                }
                break;
            case AgentEventKind.SteeringApplied:
                AgentStep = $"Iteration {agentEvent.Iteration}: applied steering — {agentEvent.Text}";
                var steeringAssistant = _activeAssistant;
                if (steeringAssistant is not null
                    && !string.IsNullOrWhiteSpace(agentEvent.Text)
                    && !steeringAssistant.HasSteering(agentEvent.Text))
                {
                    steeringAssistant.AddSteering(agentEvent.Text);
                    RequestChatScroll();
                }
                break;
            case AgentEventKind.ProjectPlanUpdated:
                ApplyProjectPlan(agentEvent.Text);
                AgentStep = "Task plan updated.";
                break;
            case AgentEventKind.SubagentProgress:
                AgentStep = agentEvent.Text ?? "Subagent working.";
                if (_activeAssistant is not null)
                {
                    var subagentActivity = GetOrCreateToolActivity(agentEvent);
                    subagentActivity.ReportSubagentProgress(AgentStep);
                }
                break;

            case AgentEventKind.TaskStarted:
                AgentStep = "Task started.";
                break;

            case AgentEventKind.StateChanged:
                if (!string.IsNullOrWhiteSpace(agentEvent.Text))
                {
                    AgentStep = agentEvent.Text;
                }

                break;

            case AgentEventKind.IterationStarted:
                IterationCount = agentEvent.Iteration;
                DiscardSpeculativeFileActivity();
                _reasoningWindow.Clear();
                _activeAssistant?.CompleteThinking();
                var assistant = _activeAssistant;
                if (assistant is not null
                    && assistant.Content.Length > 0
                    && !assistant.Content.EndsWith("\n\n", StringComparison.Ordinal))
                {
                    assistant.Content += "\n\n";
                }

                AgentStep = MaxIterations > 0
                    ? $"Iteration {agentEvent.Iteration} of {MaxIterations}: preparing the model request…"
                    : $"Iteration {agentEvent.Iteration}: preparing the model request…";
                break;

            case AgentEventKind.ModelRequestStarted:
                if (!string.IsNullOrWhiteSpace(agentEvent.Text))
                {
                    AgentStep = agentEvent.Text;
                }

                break;

            case AgentEventKind.ModelSwitched:
                var switchedModel = ResolveSwitchedModel(agentEvent);
                if (switchedModel is not null)
                {
                    _activeRequestModel = switchedModel;
                    _suppressSelectionSave = true;
                    try
                    {
                        SelectedModel = switchedModel;
                    }
                    finally
                    {
                        _suppressSelectionSave = false;
                    }

                    if (_activeAssistant is { } switchedAssistant)
                    {
                        SetActiveAssistantFooter(switchedAssistant, $"{switchedModel.ModelId} · generating…");
                    }
                }

                var switchNotice = agentEvent.Text ?? "Switched to another available model.";
                AgentStep = switchNotice;
                SetStatus(switchNotice, isError: false);
                break;

            case AgentEventKind.TextDelta:
                var activeAssistant = _activeAssistant;
                if (activeAssistant is not null && !string.IsNullOrEmpty(agentEvent.Text))
                {
                    activeAssistant.AppendText(agentEvent.Text);
                    RequestChatScroll();
                }

                break;

            case AgentEventKind.ReasoningDelta:
                var reasoningAssistant = _activeAssistant;
                if (reasoningAssistant is not null && !string.IsNullOrEmpty(agentEvent.Text))
                {
                    reasoningAssistant.AppendReasoning(agentEvent.Iteration, agentEvent.Text);
                    TrackStreamingReasoning(agentEvent);
                    RequestChatScroll();
                }

                break;

            case AgentEventKind.ModelResponseReceived:
                UpdateTokenUsage(agentEvent.PromptTokens, agentEvent.CompletionTokens, agentEvent.GenerationDuration, agentEvent.Elapsed);
                _activeAssistant?.CompleteThinking(agentEvent.Iteration);
                _reasoningWindow.Clear();
                // If the response carried a tool call, its event is queued right behind this one and adopts or removes
                // the speculative row. At idle, any surviving provisional row came from a plain answer: drop it.
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.ContextIdle,
                    new Action(() =>
                    {
                        if (_speculativeFileActivity is { IsPreparing: true })
                        {
                            DiscardSpeculativeFileActivity();
                        }
                    }));
                AgentStep = $"Iteration {agentEvent.Iteration}: model response received.";
                break;

            case AgentEventKind.ToolCallStreaming:
                var streamingCall = GetOrCreateToolActivity(agentEvent);
                streamingCall.ApplyStreamingProgress(agentEvent.ToolName ?? string.Empty, agentEvent.ToolArguments, agentEvent.Iteration);
                break;

            case AgentEventKind.ToolCallRequested:
                _activeAssistant?.CompleteThinking(agentEvent.Iteration);
                var requested = GetOrCreateToolActivity(agentEvent);
                requested.MarkRequested(agentEvent.ToolArguments ?? "{}", agentEvent.Iteration);
                AgentStep = $"Iteration {agentEvent.Iteration}: model requested {requested.ToolName}.";
                break;

            case AgentEventKind.ToolCallRejected:
                var rejected = GetOrCreateToolActivity(agentEvent);
                rejected.Reject(
                    agentEvent.ToolResult ?? ToolResult.Fail("invalid_tool_call", agentEvent.Error ?? "The tool call was rejected."),
                    agentEvent.Iteration);
                AgentStep = $"Iteration {agentEvent.Iteration}: {rejected.ToolName} was rejected before execution.";
                _logger.LogWarning(
                    "Agent tool call {ToolName} was rejected before execution: {Summary}",
                    rejected.ToolName,
                    rejected.ResultSummary);
                break;

            case AgentEventKind.ToolExecutionStarted:
                var running = GetOrCreateToolActivity(agentEvent);
                running.MarkRunning(agentEvent.Iteration);
                AgentStep = $"Iteration {agentEvent.Iteration}: executing {running.ToolName}…";
                break;

            case AgentEventKind.ToolOutput:
                if (!string.IsNullOrWhiteSpace(agentEvent.Text) && _activeAssistant is not null)
                {
                    var streaming = GetOrCreateToolActivity(agentEvent);
                    streaming.ReportOutputProgress(agentEvent.Text);
                    AgentStep = agentEvent.Text;
                }
                break;

            case AgentEventKind.ToolExecutionCompleted:
                var completed = GetOrCreateToolActivity(agentEvent);
                completed.Complete(
                    agentEvent.ToolResult ?? ToolResult.Ok(string.Empty, "Completed without a result payload."),
                    agentEvent.Elapsed ?? TimeSpan.Zero,
                    agentEvent.Iteration);
                AgentStep = $"Iteration {agentEvent.Iteration}: {completed.ToolName} completed — {completed.ResultSummary}";
                break;

            case AgentEventKind.ToolExecutionFailed:
                var failed = GetOrCreateToolActivity(agentEvent);
                failed.Complete(
                    agentEvent.ToolResult ?? ToolResult.Fail("tool_error", agentEvent.Error ?? "The tool call failed."),
                    agentEvent.Elapsed ?? TimeSpan.Zero,
                    agentEvent.Iteration);
                AgentStep = $"Iteration {agentEvent.Iteration}: {failed.ToolName} failed — {failed.ResultSummary}";
                break;

            case AgentEventKind.ContinuationRequested:
                AgentStep = $"Iteration {agentEvent.Iteration}: continuing — {agentEvent.Text}";
                _logger.LogInformation(
                    "Agent continued after iteration {Iteration}: {Text}",
                    agentEvent.Iteration,
                    agentEvent.Text);
                break;

            case AgentEventKind.TaskCompleted:
                DiscardSpeculativeFileActivity();
                AgentStep = "Task completed.";
                break;

            case AgentEventKind.TaskCancelled:
                DiscardSpeculativeFileActivity();
                AgentStep = "Task cancelled.";
                break;

            case AgentEventKind.MaxIterationsReached:
                AgentStep = agentEvent.Error ?? "Maximum iteration limit reached before a final answer.";
                break;

            case AgentEventKind.TaskFailed:
                DiscardSpeculativeFileActivity();
                AgentStep = agentEvent.Error ?? "Agent task failed.";
                break;
        }

        UpdateAgentLoader(agentEvent);
    }

    /// <summary>
    /// Keeps the in-chat loader intelligent: the operation comes from <see cref="AgentOperationResolver"/>, while the
    /// detail line uses the concrete target (file, query, command, or subagent progress) the tool is working on.
    /// </summary>
    private void UpdateAgentLoader(AgentEvent agentEvent)
    {
        var assistant = _activeAssistant;
        if (assistant is null)
        {
            return;
        }

        var operation = AgentOperationResolver.ForEvent(agentEvent);
        if (operation is null)
        {
            return;
        }

        var toolDetail = ToolLoaderTarget(agentEvent);
        var planLabel = _activePlanMode ? "plan" : null;
        var detail = agentEvent.Kind switch
        {
            AgentEventKind.TaskStarted => planLabel is null ? "Preparing the workspace" : "Preparing a read-only plan",
            AgentEventKind.IterationStarted => MaxIterations > 0
                ? $"Iteration {agentEvent.Iteration} of {MaxIterations}"
                : $"Iteration {agentEvent.Iteration}",
            AgentEventKind.ModelRequestStarted => $"Waiting for {_activeRequestModel?.DisplayName ?? SelectedModel?.DisplayName ?? "the model"}",
            AgentEventKind.ModelSwitched => $"Switched to {_activeRequestModel?.DisplayName ?? agentEvent.ModelDisplayName ?? agentEvent.ModelId ?? "another model"}",
            AgentEventKind.PromptProgress when agentEvent.PromptProgress is { } promptProgress => PromptProgressFormatter.FormatDetail(promptProgress),
            AgentEventKind.PromptProgress => agentEvent.Text ?? string.Empty,
            AgentEventKind.ModelResponseReceived => "Deciding the next step",
            AgentEventKind.TextDelta or AgentEventKind.ReasoningDelta => string.Empty,
            AgentEventKind.SteeringApplied => agentEvent.Text ?? "Applying your steering message",
            AgentEventKind.ContextCompacted => agentEvent.Text ?? "Summarizing earlier context",
            AgentEventKind.SubagentProgress => string.IsNullOrWhiteSpace(agentEvent.Text) ? toolDetail : agentEvent.Text,
            AgentEventKind.ToolOutput => string.IsNullOrWhiteSpace(agentEvent.Text) ? toolDetail : agentEvent.Text,
            AgentEventKind.ToolCallStreaming or AgentEventKind.ToolCallRequested or AgentEventKind.ToolCallRejected
                or AgentEventKind.ToolExecutionStarted or AgentEventKind.ToolExecutionCompleted
                or AgentEventKind.ToolExecutionFailed => toolDetail,
            AgentEventKind.ChangesVerified or AgentEventKind.ChangeVerificationFailed => agentEvent.Text ?? toolDetail,
            AgentEventKind.ContinuationRequested => agentEvent.Text ?? "Continuing the task",
            AgentEventKind.StateChanged => toolDetail.Length > 0 ? toolDetail : agentEvent.Text ?? string.Empty,
            _ => string.Empty,
        };

        var label = agentEvent.Kind switch
        {
            AgentEventKind.ChangesVerified => "Verifying changes",
            AgentEventKind.ChangeVerificationFailed => "Fixing verification problem",
            AgentEventKind.ToolCallRejected => "Adjusting tool call",
            AgentEventKind.SteeringApplied => "Applying steering",
            AgentEventKind.ModelSwitched => "Switching model",
            AgentEventKind.PromptProgress => PromptProgressFormatter.Label,
            _ => null,
        };

        var loaderToolName = agentEvent.ToolName;
        if (agentEvent.Kind == AgentEventKind.ReasoningDelta
            && _speculativeFileActivity is { IsPreparing: true } speculative)
        {
            // The model is still thinking its way through a file creation; reflect that in the live status row.
            operation = AgentOperation.Creating;
            detail = speculative.FilePath;
            label = null;
            loaderToolName = speculative.ToolName;
        }

        assistant.SetLoader(operation.Value, detail, label, loaderToolName);
    }

    private static bool IsFileCreationTool(string? toolName) =>
        string.Equals(toolName, "create_file", StringComparison.OrdinalIgnoreCase)
        || string.Equals(toolName, "write_file", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Feeds streamed reasoning into <see cref="FileCreationIntentDetector"/> so providers that do not stream partial
    /// tool arguments can still show a pending "Creating file" row while the model generates the call.
    /// </summary>
    private void TrackStreamingReasoning(AgentEvent agentEvent)
    {
        var assistant = _activeAssistant;
        if (assistant is null || string.IsNullOrEmpty(agentEvent.Text))
        {
            return;
        }

        _reasoningWindow.Append(agentEvent.Text);
        if (_reasoningWindow.Length > 2400)
        {
            _reasoningWindow.Remove(0, _reasoningWindow.Length - 2000);
        }

        var intent = FileCreationIntentDetector.Detect(_reasoningWindow.ToString());
        if (intent is null)
        {
            return;
        }

        // The thought usually names only the section/page it is about to change; use the file the turn is working on.
        var targetPath = !string.IsNullOrWhiteSpace(intent.Path) ? intent.Path : _lastFilePath;
        var speculative = _speculativeFileActivity;
        if (speculative is null
            || speculative.Iteration != agentEvent.Iteration
            || !assistant.Activities.Contains(speculative))
        {
            DiscardSpeculativeFileActivity();
            speculative = new ToolActivityViewModel(
                $"speculative|{agentEvent.Iteration}|{Guid.NewGuid():N}",
                intent.ToolName,
                "{}",
                agentEvent.Iteration)
            {
                IsSpeculative = true,
            };
            assistant.Activities.Add(speculative);
            while (assistant.Activities.Count > 400)
            {
                assistant.Activities.RemoveAt(0);
            }

            _speculativeFileActivity = speculative;
            RequestChatScroll();
        }

        speculative.ApplySpeculativeProgress(intent.ToolName, targetPath, agentEvent.Iteration);
    }

    private void DiscardSpeculativeFileActivity()
    {
        var speculative = _speculativeFileActivity;
        _speculativeFileActivity = null;
        if (speculative is not null)
        {
            _activeAssistant?.Activities.Remove(speculative);
        }
    }

    private string ToolLoaderTarget(AgentEvent agentEvent)
    {
        var assistant = _activeAssistant;
        if (assistant is null || string.IsNullOrWhiteSpace(agentEvent.ToolName))
        {
            return string.Empty;
        }

        var tool = assistant.FindToolActivity(ToolActivityKey(agentEvent));
        if (tool is null)
        {
            return string.Empty;
        }

        return !string.IsNullOrWhiteSpace(tool.FilePath) ? tool.FilePath : tool.PrimaryText;
    }

    private void ApplyProjectPlan(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return;
        }

        var firstLine = lines[0].Trim();
        var separator = firstLine.LastIndexOf(" · ", StringComparison.Ordinal);
        var goal = (separator > 0 ? firstLine[..separator] : firstLine).Trim();
        var state = separator > 0 ? firstLine[(separator + 3)..].Trim() : "in_progress";

        var steps = new List<ProjectPlanStepViewModel>();
        for (var index = 1; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var glyph = line[0] is '✓' or '▶' or '○' ? line[..1] : "○";
            var stepText = line[0] is '✓' or '▶' or '○' ? line[1..].Trim() : line;
            if (stepText.Length > 0)
            {
                steps.Add(new ProjectPlanStepViewModel(glyph, stepText));
            }
        }

        ProjectPlanRaw = text;
        var message = _activeAssistant ?? Messages.LastOrDefault(item => item.IsAssistant);
        message?.GetOrCreateTodoList().Update(goal, state, steps, text);
    }

    private void ClearProjectPlan()
    {
        ProjectPlanRaw = string.Empty;
    }

    public async Task ReloadProjectPlanAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeConversationId))
        {
            ClearProjectPlan();
            return;
        }

        var root = _workspacePath ?? _paths.GetGeneralChatWorkspace(_activeConversationId);
        try
        {
            var plan = await _projectContext.GetPlanOrNullAsync(root, _activeConversationId, CancellationToken.None);
            if (plan is null)
            {
                ClearProjectPlan();
            }
            else
            {
                ApplyProjectPlan(ProjectContextService.Format(plan));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not reload the saved task plan.");
        }
    }

    private void SettlePendingToolActivities(ChatMessageViewModel assistant, AgentState finalState)
    {
        var reason = finalState switch
        {
            AgentState.Completed => "The tool call did not finish.",
            AgentState.Cancelled => "Cancelled before the tool call completed.",
            _ => "The task stopped before the tool call completed.",
        };
        foreach (var activity in assistant.Activities.OfType<ToolActivityViewModel>().Where(item => item.IsPreparing).ToArray())
        {
            activity.Reject(ToolResult.Fail("incomplete_tool_call", reason), activity.Iteration);
        }
    }

    /// <summary>
    /// Stable identity for a tool call: provider call id when present (so streamed fragments, the final request and
    /// the result all share one row even if the tool name arrived in pieces), otherwise iteration plus tool name.
    /// </summary>
    private static string ToolActivityKey(AgentEvent agentEvent) =>
        !string.IsNullOrWhiteSpace(agentEvent.ToolCallId)
            ? $"{agentEvent.Iteration}|{agentEvent.ToolCallId}"
            : $"{agentEvent.Iteration}|{agentEvent.ToolName?.Trim()}";

    private ToolActivityViewModel GetOrCreateToolActivity(AgentEvent agentEvent)
    {
        var assistant = _activeAssistant
            ?? throw new InvalidOperationException("Tool activity arrived without an active assistant message.");
        var toolName = string.IsNullOrWhiteSpace(agentEvent.ToolName) ? "(unnamed tool)" : agentEvent.ToolName.Trim();
        var key = ToolActivityKey(agentEvent);
        var existing = assistant.FindToolActivity(key);
        if (existing is not null)
        {
            existing.UpdateToolName(toolName);
            RememberToolPath(existing);
            return existing;
        }

        var speculative = _speculativeFileActivity;
        if (speculative is not null)
        {
            if (agentEvent.Kind is AgentEventKind.ToolCallStreaming or AgentEventKind.ToolCallRequested
                && IsFileMutationTool(toolName)
                && speculative.Iteration == agentEvent.Iteration)
            {
                _speculativeFileActivity = null;
                speculative.Adopt(key, toolName, agentEvent.ToolCallId ?? string.Empty);
                RememberToolPath(speculative);
                return speculative;
            }

            // The real call is for something else (or the call was rejected before a request event): the provisional
            // file row was only a guess, so remove it and let the real row take its place.
            DiscardSpeculativeFileActivity();
        }

        var created = new ToolActivityViewModel(
            key,
            toolName,
            agentEvent.ToolArguments ?? "{}",
            agentEvent.Iteration,
            agentEvent.ToolCallId);
        assistant.Activities.Add(created);
        while (assistant.Activities.Count > 400)
        {
            assistant.Activities.RemoveAt(0);
        }

        RememberToolPath(created);
        RequestChatScroll();
        return created;
    }

    /// <summary>Tracks the last workspace file touched in this turn so a speculative row can name it.</summary>
    private void RememberToolPath(ToolActivityViewModel activity)
    {
        if (string.IsNullOrWhiteSpace(activity.FilePath))
        {
            return;
        }

        var toolName = activity.ToolName;
        if (toolName.Equals("read_file", StringComparison.OrdinalIgnoreCase)
            || toolName.Equals("read_symbol", StringComparison.OrdinalIgnoreCase)
            || IsFileMutationTool(toolName))
        {
            _lastFilePath = activity.FilePath;
        }
    }

    private static bool IsFileMutationTool(string? toolName) =>
        IsFileCreationTool(toolName)
        || string.Equals(toolName, "edit_file", StringComparison.OrdinalIgnoreCase)
        || string.Equals(toolName, "replace_text", StringComparison.OrdinalIgnoreCase)
        || string.Equals(toolName, "apply_patch", StringComparison.OrdinalIgnoreCase)
        || string.Equals(toolName, "delete_file", StringComparison.OrdinalIgnoreCase);

    private void ApplyAgentResult(
        AgentRunResult result,
        ModelDescriptor model,
        ChatMessageViewModel assistantViewModel,
        ChatMessage userMessage,
        TimeSpan elapsed)
    {
        var finalModel = _activeRequestModel ?? model;
        IterationCount = result.Iterations;
        DiscardSpeculativeFileActivity();
        SettlePendingToolActivities(assistantViewModel, result.FinalState);

        switch (result.FinalState)
        {
            case AgentState.Completed:
                var finalResponse = result.FinalResponse ?? assistantViewModel.Content;
                if (string.IsNullOrWhiteSpace(assistantViewModel.Content) && !string.IsNullOrWhiteSpace(finalResponse))
                {
                    assistantViewModel.Content = finalResponse;
                }

                if (string.IsNullOrWhiteSpace(assistantViewModel.Content))
                {
                    assistantViewModel.Content = "The agent completed without returning a response.";
                    assistantViewModel.IsError = true;
                    SetActiveAssistantFooter(assistantViewModel, $"{finalModel.ModelId} · agent · empty response");
                    AgentStep = "The agent completed without returning a response.";
                    SetStatus("The agent completed without returning a response.", isError: true);
                    _logger.LogError("Agent task {TaskId} completed without a final response.", result.TaskId);
                    if (System.Windows.Application.Current?.MainWindow?.IsActive != true)
                    {
                        System.Media.SystemSounds.Hand.Play();
                    }
                    break;
                }

                if (System.Windows.Application.Current?.MainWindow?.IsActive != true)
                {
                    System.Media.SystemSounds.Asterisk.Play();
                }

                SetActiveAssistantFooter(
                    assistantViewModel,
                    $"{finalModel.ModelId} · agent · {result.Iterations} iter · {result.ToolCallsExecuted} tool(s) · {elapsed.TotalSeconds:0.0}s");
                AgentStep = $"Completed in {result.Iterations} iteration(s) with {result.ToolCallsExecuted} executed tool call(s).";
                SetStatus(
                    $"Agent completed in {result.Iterations} iteration(s) · {result.ToolCallsExecuted} tool call(s) · {elapsed.TotalSeconds:0.0}s",
                    isError: false);
                _logger.LogInformation(
                    "Agent task {TaskId} completed: {Iterations} iteration(s), {ToolCalls} tool call(s), {ElapsedMs} ms.",
                    result.TaskId,
                    result.Iterations,
                    result.ToolCallsExecuted,
                    elapsed.TotalMilliseconds);
                break;

            case AgentState.Cancelled:
                if (string.IsNullOrEmpty(assistantViewModel.Content))
                {
                    assistantViewModel.Content = "Agent task cancelled before any text was returned.";
                    assistantViewModel.IsError = true;
                }

                SetActiveAssistantFooter(assistantViewModel, $"{finalModel.ModelId} · agent · cancelled after {elapsed.TotalSeconds:0.0}s");
                AgentStep = $"Cancelled by the user after {result.Iterations} iteration(s).";
                SetStatus("Agent task cancelled.", isError: false);
                _logger.LogInformation("Agent task {TaskId} was cancelled by the user.", result.TaskId);
                break;

            default:
                var error = string.IsNullOrWhiteSpace(result.Error)
                    ? $"The agent stopped in state {result.FinalState}."
                    : result.Error!;
                if (string.IsNullOrEmpty(assistantViewModel.Content))
                {
                    assistantViewModel.Content = $"Agent task failed: {error}";
                }
                else
                {
                    assistantViewModel.Content += $"\n\n[Agent stopped — {error}]";
                }

                assistantViewModel.IsError = true;
                SetActiveAssistantFooter(
                    assistantViewModel,
                    $"{finalModel.ModelId} · agent · {result.FinalState} · {result.Iterations} iter · {result.ToolCallsExecuted} tool(s)");
                AgentStep = error;
                SetStatus(error, isError: true);
                _logger.LogWarning(
                    "Agent task {TaskId} ended as {FinalState} after {Iterations} iteration(s): {Error}",
                    result.TaskId,
                    result.FinalState,
                    result.Iterations,
                    error);
                break;
        }
    }

    private void LoadTaskChanges(string workspace, string taskId, ChatMessageViewModel assistantViewModel)
    {
        try
        {
            var records = _changes.GetChanges(workspace)
                .Where(change => string.Equals(change.TaskId, taskId, StringComparison.Ordinal))
                .OrderByDescending(change => change.CreatedAt)
                .ToList();
            if (records.Count == 0)
            {
                return;
            }

            assistantViewModel.Changes.Clear();
            foreach (var record in records)
            {
                assistantViewModel.Changes.Add(new ChangeReviewItemViewModel(record, expanded: assistantViewModel.Changes.Count == 0));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load change records for agent task {TaskId}.", taskId);
        }
    }

    private async Task UndoChangeAsync(ChangeReviewItemViewModel item)
    {
        if (IsSending || !item.CanUndo)
        {
            return;
        }

        var workspace = WorkspaceChangeRoot;
        if (string.IsNullOrWhiteSpace(workspace))
        {
            item.SetNotice("Open the project folder before undoing this change.");
            return;
        }

        if (!Confirm(
            $"Undo {item.RelativePath}?\n\nMOSMOS restores the content from before this change. Undo is refused if the file was edited outside MOSMOS or has unsaved editor changes.",
            "Undo change",
            "Undo"))
        {
            return;
        }

        item.IsBusy = true;
        try
        {
            var result = await _changes.RollbackChangeAsync(workspace, item.ChangeId);
            if (result.Change is not null)
            {
                item.Update(result.Change);
            }

            item.SetNotice(result.Message);
            SetStatus(result.Message, isError: !result.Success);
            _logger.LogInformation(
                "User undo for change {ChangeId} ({Path}): success={Success} message={Message}",
                item.ChangeId,
                item.RelativePath,
                result.Success,
                result.Message);
            if (result.Success)
            {
                PersistActiveConversation();
            }
        }
        catch (Exception ex)
        {
            item.SetNotice($"Undo failed: {ex.Message}");
            _logger.LogError(ex, "Could not undo change {ChangeId} ({Path}).", item.ChangeId, item.RelativePath);
            SetStatus($"Undo failed: {ex.Message}", isError: true);
        }
        finally
        {
            item.IsBusy = false;
        }
    }
}
