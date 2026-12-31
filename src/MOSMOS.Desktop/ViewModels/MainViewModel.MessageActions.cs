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
/// Message retry/edit/branch/rewind actions and recorded workspace changes for the main window.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private bool IsMessageActionable(ChatMessageViewModel message) =>
        Messages.Contains(message) && !message.IsStreaming;

    private bool CanRetryMessage(ChatMessageViewModel message) =>
        IsMessageActionable(message) && (message.IsUser || FindPreviousUserIndex(message) >= 0);

    private bool CanEditMessage(ChatMessageViewModel message) =>
        IsMessageActionable(message) && message.IsUser;

    private bool CanBranchMessage(ChatMessageViewModel message) =>
        IsMessageActionable(message);

    private bool CanRewindMessage(ChatMessageViewModel message) =>
        IsMessageActionable(message) && Messages.IndexOf(message) < Messages.Count - 1;

    private int FindPreviousUserIndex(ChatMessageViewModel message)
    {
        var index = Messages.IndexOf(message);
        if (index < 0)
        {
            return -1;
        }

        var start = message.IsUser ? index : index - 1;
        for (var i = start; i >= 0; i--)
        {
            if (Messages[i].IsUser)
            {
                return i;
            }
        }

        return -1;
    }

    private void RemoveMessagesFrom(int index)
    {
        for (var i = Messages.Count - 1; i >= index; i--)
        {
            Messages.RemoveAt(i);
        }
    }

    private void PersistAfterTruncation()
    {
        if (Messages.Count == 0)
        {
            try
            {
                _chatHistoryStore.DeleteConversation(_activeConversationId);
                var conversations = _chatHistoryStore.Load().OrderByDescending(item => item.UpdatedAt).ToList();
                UpdateRecentChatSummaries(conversations);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove the emptied conversation {ConversationId} from history.", _activeConversationId);
            }

            return;
        }

        PersistActiveConversation();
    }

    private async Task RetryMessageAsync(ChatMessageViewModel message)
    {
        if (IsSending || !CanRetryMessage(message))
        {
            return;
        }

        var userIndex = FindPreviousUserIndex(message);
        if (userIndex < 0)
        {
            return;
        }

        var userViewModel = Messages[userIndex];
        var displayText = userViewModel.Content;
        var contextContent = userViewModel.ContextContent ?? displayText;
        var includedFiles = userViewModel.IncludedFiles;
        var images = userViewModel.Images;
        var planMode = userViewModel.PlanMode;

        try
        {
            if (!TryResolveRequestModel(displayText, planMode, out var model, out var currentSettings))
            {
                return;
            }

            RemoveMessagesFrom(userIndex);
            PersistAfterTruncation();
            await ExecuteUserTurnAsync(displayText, contextContent, includedFiles, images, model, currentSettings, planMode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Retrying a message failed.");
            SetStatus($"Retry failed: {ex.Message}", isError: true);
        }
    }

    private async Task EditMessageAsync(ChatMessageViewModel message)
    {
        if (IsSending || !CanEditMessage(message))
        {
            return;
        }

        var index = Messages.IndexOf(message);
        if (index < 0)
        {
            return;
        }

        try
        {
            var (files, images, skipped) = await RestoreIncludedAttachmentsAsync(message.IncludedFiles);
            var content = message.Content;
            var planMode = message.PlanMode;
            RemoveMessagesFrom(index);
            RebuildModelHistory();
            PersistAfterTruncation();
            ClearIncludedFiles();
            foreach (var file in files)
            {
                IncludedFiles.Add(file);
            }
            foreach (var image in images)
            {
                IncludedImages.Add(image);
            }

            InputText = content;
            IsPlanMode = planMode;
            if (skipped.Count > 0)
            {
                SetComposerNotice($"Some attachments could not be restored: {string.Join("; ", skipped)}.", isError: true);
            }

            SetStatus("Message moved to the composer for editing. Send it again to continue the conversation.", isError: false);
            RequestChatScroll();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Editing a message failed.");
            SetStatus($"Could not edit the message: {ex.Message}", isError: true);
        }
    }

    private async Task<(List<IncludedFileViewModel> Files, List<IncludedImageViewModel> Images, List<string> Skipped)> RestoreIncludedAttachmentsAsync(
        IReadOnlyList<string>? relativePaths)
    {
        var files = new List<IncludedFileViewModel>();
        var images = new List<IncludedImageViewModel>();
        var skipped = new List<string>();
        if (relativePaths is null || relativePaths.Count == 0)
        {
            return (files, images, skipped);
        }

        var workspace = _workspacePath;
        var totalBytes = 0L;
        foreach (var relativePath in relativePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                continue;
            }

            if (!ExternalAttachmentLoader.TryResolvePath(workspace, relativePath, out var candidate, out _))
            {
                skipped.Add($"'{relativePath}' is no longer available (it needs an open project folder or an absolute path)");
                continue;
            }

            var isExternal = !ExternalAttachmentLoader.IsInsideWorkspace(workspace, candidate);
            if (ImageAttachmentRules.IsSupportedExtension(Path.GetExtension(candidate)))
            {
                if (images.Count >= ImageAttachmentRules.MaximumImagesPerMessage)
                {
                    skipped.Add($"'{relativePath}' exceeded the image limit");
                    continue;
                }

                var imageLoad = isExternal
                    ? await ExternalAttachmentLoader.LoadImageAsync(candidate)
                    : await WorkspaceImageLoader.LoadAsync(workspace!, candidate);
                if (!imageLoad.Success)
                {
                    skipped.Add($"'{relativePath}' is no longer available");
                    continue;
                }

                if (images.Any(image => string.Equals(image.FullPath, imageLoad.FullPath, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                images.Add(new IncludedImageViewModel(imageLoad));
                continue;
            }

            if (files.Count >= MaximumIncludedFiles)
            {
                skipped.Add($"'{relativePath}' exceeded the file limit");
                continue;
            }

            var load = isExternal
                ? await ExternalAttachmentLoader.LoadTextAsync(candidate)
                : await _editing.LoadEditorFileAsync(workspace!, candidate);
            if (!load.Success || !load.Exists)
            {
                skipped.Add($"'{relativePath}' is no longer available");
                continue;
            }

            if (files.Any(file => string.Equals(file.FullPath, load.FullPath, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (totalBytes + load.SizeBytes > MaximumIncludedFileBytes)
            {
                skipped.Add($"'{relativePath}' exceeds the attachment size limit");
                continue;
            }

            totalBytes += load.SizeBytes;
            files.Add(new IncludedFileViewModel(load));
        }

        return (files, images, skipped);
    }

    private void BranchConversation(ChatMessageViewModel message)
    {
        if (IsSending || !CanBranchMessage(message))
        {
            return;
        }

        var index = Messages.IndexOf(message);
        if (index < 0)
        {
            return;
        }

        PersistActiveConversation();
        RemoveMessagesFrom(index + 1);
        _activeConversationId = Guid.NewGuid().ToString("N");
        _activeConversationProjectPath = WorkspacePath;
        ClearProjectPlan();
        RebuildModelHistory();
        PersistActiveConversation();
        SetStatus("Branched into a new conversation from this message. The original chat is unchanged.", isError: false);
        RequestChatScroll();
    }

    private void RewindConversation(ChatMessageViewModel message)
    {
        if (IsSending || !CanRewindMessage(message))
        {
            return;
        }

        var index = Messages.IndexOf(message);
        if (index < 0)
        {
            return;
        }

        RemoveMessagesFrom(index + 1);
        ClearProjectPlan();
        ResetAgentPanel();
        RebuildModelHistory();
        PersistAfterTruncation();
        SetStatus("Rewound the conversation to this message. Workspace files were not changed.", isError: false);
        RequestChatScroll();
    }

    private void OnChangeRecorded(object? sender, FileChangeRecord change)
    {
        var app = Application.Current;
        if (app is not null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(new Action(() => ApplyRecordedChange(change)));
            return;
        }

        ApplyRecordedChange(change);
    }

    private void ApplyRecordedChange(FileChangeRecord change)
    {
        if (_disposed)
        {
            return;
        }

        foreach (var message in Messages)
        {
            var item = message.Changes.FirstOrDefault(
                candidate => string.Equals(candidate.ChangeId, change.Id, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                continue;
            }

            item.Update(change);
            if (change.Status is FileChangeStatus.Conflict or FileChangeStatus.Rejected && !string.IsNullOrWhiteSpace(change.Error))
            {
                item.SetNotice(change.Error);
            }
        }
    }

    private Dictionary<string, FileChangeRecord> LoadWorkspaceChangeMap()
    {
        var map = new Dictionary<string, FileChangeRecord>(StringComparer.OrdinalIgnoreCase);
        var root = WorkspaceChangeRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            return map;
        }

        try
        {
            foreach (var record in _changes.GetChanges(root))
            {
                map[record.Id] = record;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not restore change records for workspace {WorkspaceRoot}.", root);
        }

        return map;
    }
}
