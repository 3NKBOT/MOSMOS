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
/// Tool approval prompts, clarifying questions and workspace trust for the main window.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private async Task<ToolApprovalDecision> RequestToolApprovalAsync(
        ToolApprovalRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (IsFullAccess)
        {
            return ToolApprovalDecision.Allow;
        }

        if (ToolPermissionCatalog.IsCommandTool(request.ToolName)
            && _sessionCommandApprovals.IsApproved(request.Path, request.CommandLine))
        {
            _logger.LogInformation(
                "Approved {Tool} '{Command}' from this session's always-allow grants.",
                request.ToolName,
                request.CommandLine);
            return ToolApprovalDecision.Allow;
        }

        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return ToolApprovalDecision.Deny("No UI dispatcher is available for approval.");
        }

        var outcome = await app.Dispatcher.InvokeAsync(() =>
        {
            var dialog = new ToolApprovalWindow(request);
            var owner = app.MainWindow;
            if (owner is not null && !ReferenceEquals(owner, dialog) && owner.IsVisible)
            {
                dialog.Owner = owner;
            }

            dialog.ShowDialog();
            return (dialog.Approved, dialog.AllowAlways);
        });

        if (!outcome.Approved)
        {
            _logger.LogInformation("User declined {Tool} on {Path}.", request.ToolName, request.Path);
            return ToolApprovalDecision.Deny("User declined the operation.");
        }

        if (outcome.AllowAlways && _sessionCommandApprovals.Remember(request.Path, request.CommandLine))
        {
            _logger.LogInformation(
                "User allowed '{Command}' for the rest of this session.",
                request.CommandLine);
        }

        return ToolApprovalDecision.Allow;
    }

    private async Task<AskUserAnswer> RequestUserAnswerAsync(
        AskUserRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return AskUserAnswer.Skipped;
        }

        if (app.Dispatcher.CheckAccess())
        {
            return await ShowQuestionAsync(request, cancellationToken);
        }

        return await await app.Dispatcher.InvokeAsync(() => ShowQuestionAsync(request, cancellationToken));
    }

    private async Task<AskUserAnswer> ShowQuestionAsync(AskUserRequest request, CancellationToken cancellationToken)
    {
        if (_pendingQuestion is not null)
        {
            return AskUserAnswer.Skipped;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<AskUserAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingQuestion = completion;
        QuestionOptions.Clear();
        foreach (var option in request.Options)
        {
            QuestionOptions.Add(option);
        }

        OnPropertyChanged(nameof(HasQuestionOptions));
        QuestionText = request.Question;
        QuestionAnswerText = string.Empty;
        IsQuestionPending = true;
        QuestionFocusRequested?.Invoke(this, EventArgs.Empty);

        using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        try
        {
            return await completion.Task;
        }
        finally
        {
            if (ReferenceEquals(_pendingQuestion, completion))
            {
                _pendingQuestion = null;
                IsQuestionPending = false;
                QuestionOptions.Clear();
                OnPropertyChanged(nameof(HasQuestionOptions));
                QuestionText = string.Empty;
                QuestionAnswerText = string.Empty;
            }
        }
    }

    private void SubmitQuestionAnswer()
    {
        if (!IsQuestionPending)
        {
            return;
        }

        var answer = QuestionAnswerText.Trim();
        if (answer.Length == 0)
        {
            return;
        }

        CompletePendingQuestion(AskUserAnswer.FromUser(answer));
    }

    private void UseQuestionOption(string option)
    {
        if (!IsQuestionPending)
        {
            return;
        }

        QuestionAnswerText = option;
        QuestionFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    private void CompletePendingQuestion(AskUserAnswer answer)
    {
        _pendingQuestion?.TrySetResult(answer);
    }

    private MessageBoxResult PromptWorkspaceTrust()
    {
        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return MessageBoxResult.Cancel;
        }

        var dialog = new WorkspaceTrustWindow(WorkspaceName, _workspacePath ?? string.Empty);
        var owner = app.MainWindow;
        if (owner is not null && !ReferenceEquals(owner, dialog) && owner.IsVisible)
        {
            dialog.Owner = owner;
        }

        dialog.ShowDialog();
        return dialog.Result;
    }

    private async Task<bool> SetWorkspaceTrustAsync(bool trusted)
    {
        if (!HasWorkspace)
        {
            return false;
        }

        var workspace = _workspacePath!;
        try
        {
            await _settingsService.SaveAsync(current =>
            {
                var updatedTrusted = trusted
                    ? WorkspaceTrustPolicy.Add(current.TrustedWorkspacePaths, workspace)
                    : WorkspaceTrustPolicy.Remove(current.TrustedWorkspacePaths, workspace);
                return current with { TrustedWorkspacePaths = updatedTrusted.ToList() };
            });
            _sessionCommandApprovals.Clear();
            NotifyWorkspaceTrustChanged();
            _logger.LogInformation(
                "Workspace trust {State} for {Workspace}.",
                trusted ? "granted" : "revoked",
                workspace);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not update workspace trust for {Workspace}.", workspace);
            SetStatus($"Workspace trust could not be saved: {ex.Message}", isError: true);
            return false;
        }
    }

    private void NotifyWorkspaceTrustChanged()
    {
        OnPropertyChanged(nameof(IsWorkspaceTrusted));
        OnPropertyChanged(nameof(WorkspaceToolsStatus));
        OnPropertyChanged(nameof(WorkspaceModeLabel));
        OnPropertyChanged(nameof(ChatEmptyDescription));
        OnPropertyChanged(nameof(ComposerPlaceholder));
    }

}
