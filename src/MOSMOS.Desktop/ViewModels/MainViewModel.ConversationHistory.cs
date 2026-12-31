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
/// Conversation lifecycle, chat history and project grouping for the main window.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private void ClearConversation()
    {
        StartNewConversation();
    }

    private void StartNewConversation(bool addToProject = false)
    {
        if (IsSending)
        {
            return;
        }

        _activeConversationId = Guid.NewGuid().ToString("N");
        _activeConversationProjectPath = WorkspacePath;
        _history.Clear();
        ResetCompactedHistory();
        ContextCompactionNote = string.Empty;
        Messages.Clear();
        ClearIncludedFiles();
        ResetAgentPanel();
        ResetTokenUsage();
        SetStatus("New conversation.", isError: false);
        if (addToProject)
        {
            var activeProject = Projects.FirstOrDefault(item => string.Equals(item.Path, WorkspacePath, StringComparison.OrdinalIgnoreCase));
            if (activeProject is not null)
            {
                activeProject.IsExpanded = true;
            }

            PersistActiveConversation(allowEmpty: true);
        }

        RequestChatScroll();
    }

    private void LoadChatHistory()
    {
        try
        {
            foreach (var path in _chatHistoryStore.LoadArchivedProjects().Where(path => !string.IsNullOrWhiteSpace(path)))
                _archivedProjectPaths.Add(path);
            foreach (var path in _chatHistoryStore.LoadProjects().Where(path => !string.IsNullOrWhiteSpace(path)))
            {
                if (!_archivedProjectPaths.Contains(path))
                {
                    _projectPaths.Add(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "Could not load the project list.");
        }
        var conversations = _chatHistoryStore.Load().OrderByDescending(item => item.UpdatedAt).ToList();
        foreach (var path in conversations.Select(item => item.WorkspacePath).Append(WorkspacePath)
                     .Where(path => !string.IsNullOrWhiteSpace(path) && !_archivedProjectPaths.Contains(path!)))
            _projectPaths.Add(path!);
        UpdateRecentChatSummaries(conversations);
        if (conversations.Count == 0)
        {
            _activeConversationProjectPath = WorkspacePath;
            return;
        }

        RestoreConversation(conversations[0]);
    }

    private void OpenConversation(string id)
    {
        if (IsSending)
        {
            return;
        }

        var conversation = _chatHistoryStore.Load().FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));
        if (conversation is null)
        {
            return;
        }

        RestoreConversation(conversation);
        _ = SaveWorkspaceSelectionAsync(WorkspacePath);
        SetStatus("Conversation restored from history.", isError: false);
        RequestChatScroll();
    }

    private void RestoreConversation(ChatHistoryConversation conversation)
    {
        ApplyWorkspacePath(conversation.WorkspacePath is null ? null : NormalizeExistingDirectory(conversation.WorkspacePath));
        _activeConversationId = conversation.Id;
        _activeConversationProjectPath = conversation.WorkspacePath;
        ResetTokenUsage();
        _history.Clear();
        ResetCompactedHistory();
        ContextCompactionNote = string.Empty;
        Messages.Clear();
        ClearIncludedFiles();
        var changeMap = LoadWorkspaceChangeMap();
        foreach (var message in conversation.Messages)
        {
            var role = string.Equals(message.Role, nameof(ChatRole.User), StringComparison.OrdinalIgnoreCase)
                ? ChatRole.User
                : ChatRole.Assistant;
            var viewModel = new ChatMessageViewModel(role, message.Content, message.Footer)
            {
                IsError = message.IsError,
                WorkSummary = message.WorkSummary,
                ContextContent = message.ContextContent,
                IncludedFiles = message.IncludedFiles ?? [],
                PlanMode = message.PlanMode,
            };
            if (message.ChangeIds is { Count: > 0 })
            {
                foreach (var changeId in message.ChangeIds)
                {
                    if (changeMap.TryGetValue(changeId, out var record))
                    {
                        viewModel.Changes.Add(new ChangeReviewItemViewModel(record, expanded: viewModel.Changes.Count == 0));
                    }
                }
            }

            Messages.Add(viewModel);
            if (viewModel.IsUser && viewModel.IncludedFiles.Any(FileReference.LooksLikeImage))
            {
                _ = RestoreMessageImagesAsync(viewModel, viewModel.IncludedFiles);
            }
        }

        ResetAgentPanel();
        _ = ReloadProjectPlanAsync();
    }

    private void ToggleArchiveConversation(ChatHistorySummary summary)
    {
        if (IsSending || string.IsNullOrWhiteSpace(summary.Id))
        {
            return;
        }

        var archive = !summary.IsArchived;
        try
        {
            if (!_chatHistoryStore.SetArchived(summary.Id, archive))
            {
                SetStatus("The chat was no longer in history.", isError: true);
                return;
            }

            if (archive && string.Equals(summary.Id, _activeConversationId, StringComparison.Ordinal))
            {
                StartNewConversation();
            }

            var conversations = _chatHistoryStore.Load().OrderByDescending(item => item.UpdatedAt).ToList();
            UpdateRecentChatSummaries(conversations);
            SetStatus(archive ? "Chat archived." : "Chat restored.", isError: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not archive chat {ChatId}.", summary.Id);
            SetStatus("The chat could not be archived.", isError: true);
        }
    }

    private void ToggleArchiveProject(ProjectGroupViewModel project)
    {
        var path = project.Path;
        if (IsSending || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var archive = !project.IsArchived;
        try
        {
            if (archive)
            {
                _projectPaths.Remove(path);
                _projectPaths.RemoveWhere(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
                _archivedProjectPaths.Add(path);
                if (string.Equals(WorkspacePath, path, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_activeConversationProjectPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    ApplyWorkspacePath(null);
                    ResetAgentPanel();
                    _ = SaveWorkspaceSelectionAsync(null);
                    StartNewConversation();
                }
            }
            else
            {
                _archivedProjectPaths.Remove(path);
                _archivedProjectPaths.RemoveWhere(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
                _projectPaths.Add(path);
            }

            var projectsSaved = SaveProjects();
            var conversations = _chatHistoryStore.Load().OrderByDescending(item => item.UpdatedAt).ToList();
            UpdateRecentChatSummaries(conversations);
            SetStatus(
                archive ? "Project archived." : "Project restored.",
                isError: !projectsSaved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not archive project {ProjectPath}.", path);
            SetStatus("The project could not be archived.", isError: true);
        }
    }

    private void DeleteConversation(ChatHistorySummary summary)
    {
        if (IsSending || string.IsNullOrWhiteSpace(summary.Id))
        {
            return;
        }

        if (!Confirm($"Delete chat \"{summary.Title}\"?\n\nThis removes the chat from MOSMOS history and cannot be undone.", "Delete chat", "Delete"))
        {
            return;
        }

        try
        {
            var removed = _chatHistoryStore.DeleteConversation(summary.Id);
            var conversations = _chatHistoryStore.Load().OrderByDescending(item => item.UpdatedAt).ToList();
            if (string.Equals(summary.Id, _activeConversationId, StringComparison.Ordinal))
            {
                StartNewConversation();
            }

            UpdateRecentChatSummaries(conversations);
            SetStatus(removed ? "Chat deleted." : "The chat was already removed.", isError: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not delete chat {ChatId}.", summary.Id);
            SetStatus("The chat could not be deleted.", isError: true);
        }
    }

    private void DeleteProject(ProjectGroupViewModel project)
    {
        var path = project.Path;
        if (IsSending || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var conversations = _chatHistoryStore.Load().ToList();
        var chatCount = conversations.Count(item => string.Equals(item.WorkspacePath, path, StringComparison.OrdinalIgnoreCase));
        var message = chatCount > 0
            ? $"Delete project \"{project.Name}\" and its {chatCount} chat(s)?\n\nThis removes them from MOSMOS only. Files on disk are not changed."
            : $"Remove project \"{project.Name}\" from MOSMOS?\n\nFiles on disk are not changed.";
        if (!Confirm(message, "Delete project", "Delete"))
        {
            return;
        }

        try
        {
            if (chatCount > 0)
            {
                _chatHistoryStore.DeleteConversationsForProject(path);
            }

            _projectPaths.Remove(path);
            _projectPaths.RemoveWhere(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
            _archivedProjectPaths.Remove(path);
            _archivedProjectPaths.RemoveWhere(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
            var projectsSaved = SaveProjects();

            var remaining = _chatHistoryStore.Load().OrderByDescending(item => item.UpdatedAt).ToList();
            var activeWasHere = string.Equals(WorkspacePath, path, StringComparison.OrdinalIgnoreCase)
                || string.Equals(_activeConversationProjectPath, path, StringComparison.OrdinalIgnoreCase)
                || conversations.Any(item => string.Equals(item.Id, _activeConversationId, StringComparison.Ordinal)
                    && string.Equals(item.WorkspacePath, path, StringComparison.OrdinalIgnoreCase));
            if (activeWasHere)
            {
                ApplyWorkspacePath(null);
                ResetAgentPanel();
                _ = SaveWorkspaceSelectionAsync(null);
                StartNewConversation();
            }

            UpdateRecentChatSummaries(remaining);
            SetStatus(
                projectsSaved ? "Project deleted." : "Project deleted, but the project list could not be saved.",
                isError: !projectsSaved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not delete project {ProjectPath}.", path);
            SetStatus("The project could not be deleted.", isError: true);
        }
    }

    private async Task SaveWorkspaceSelectionAsync(string? path)
    {
        try { await _settingsService.SaveAsync(current => current with { WorkspacePath = path }); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the project selection.");
        }
    }

    private void PersistActiveConversation(bool allowEmpty = false)
    {
        var messages = Messages
            .Where(message => !message.IsStreaming && !string.IsNullOrWhiteSpace(message.Content))
            .Select(message => new ChatHistoryMessage(
                message.IsUser ? nameof(ChatRole.User) : nameof(ChatRole.Assistant),
                message.Content,
                message.Footer,
                message.IsError)
            {
                WorkSummary = message.WorkSummary,
                ChangeIds = message.Changes.Count == 0
                    ? null
                    : message.Changes.Select(change => change.ChangeId).ToArray(),
                ContextContent = message.IsUser ? message.ContextContent : null,
                IncludedFiles = message.IsUser && message.IncludedFiles.Count > 0 ? message.IncludedFiles : null,
                PlanMode = message.IsUser && message.PlanMode,
            })
            .ToArray();
        if (messages.Length == 0 && !allowEmpty)
        {
            return;
        }

        var title = messages.FirstOrDefault(message => string.Equals(message.Role, nameof(ChatRole.User), StringComparison.OrdinalIgnoreCase))?.Content
            ?? "New chat";
        title = title.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (title.Length > 48)
        {
            title = title[..48].TrimEnd() + "…";
        }

        try
        {
            var existing = _chatHistoryStore.Load();
            var archived = existing.Any(item => string.Equals(item.Id, _activeConversationId, StringComparison.Ordinal) && item.IsArchived);
            var conversations = existing
                .Where(item => !string.Equals(item.Id, _activeConversationId, StringComparison.Ordinal))
                .Append(new ChatHistoryConversation(_activeConversationId, title, DateTimeOffset.Now, _activeConversationProjectPath, messages)
                {
                    IsArchived = archived,
                })
                .OrderByDescending(item => item.UpdatedAt)
                .ToList();
            _chatHistoryStore.Save(conversations);
            UpdateRecentChatSummaries(conversations);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not persist chat history.");
            SetStatus("The conversation is open, but chat history could not be saved.", isError: true);
        }
    }

    private void UpdateRecentChatSummaries(IEnumerable<ChatHistoryConversation> conversations)
    {
        RecentChats.Clear();
        var chats = conversations.OrderByDescending(item => item.UpdatedAt).ToList();
        foreach (var conversation in chats)
        {
            if (!string.IsNullOrWhiteSpace(conversation.WorkspacePath)
                && !_archivedProjectPaths.Contains(conversation.WorkspacePath))
            {
                _projectPaths.Add(conversation.WorkspacePath);
            }

            var preview = conversation.Messages.LastOrDefault()?.Content ?? string.Empty;
            if (preview.Length > 90)
            {
                preview = preview[..90].TrimEnd() + "…";
            }

            RecentChats.Add(new ChatHistorySummary(
                conversation.Id,
                conversation.Title,
                preview,
                conversation.UpdatedAt.ToLocalTime().ToString("MMM d, HH:mm"))
            {
                IsArchived = conversation.IsArchived,
                WorkspacePath = conversation.WorkspacePath,
            });
        }
        RebuildProjects(chats);
    }

    private void RebuildProjects(IReadOnlyList<ChatHistoryConversation>? conversations = null)
    {
        conversations ??= _chatHistoryStore.Load();
        var expanded = Projects.ToDictionary(item => item.Path ?? string.Empty, item => item.IsExpanded, StringComparer.OrdinalIgnoreCase);
        Projects.Clear();
        ArchivedProjects.Clear();
        ArchivedChats.Clear();
        foreach (var path in _projectPaths
                     .Where(path => !_archivedProjectPaths.Contains(path))
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                     .Cast<string?>()
                     .Append(null))
        {
            var project = new ProjectGroupViewModel(path)
            {
                IsActive = string.Equals(path, WorkspacePath, StringComparison.OrdinalIgnoreCase),
                IsExpanded = !expanded.TryGetValue(path ?? string.Empty, out var wasExpanded) || wasExpanded
            };
            var ids = conversations.Where(item => string.Equals(item.WorkspacePath, path, StringComparison.OrdinalIgnoreCase)
                    && !item.IsArchived)
                .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var chat in RecentChats.Where(item => ids.Contains(item.Id))) project.Chats.Add(chat);
            Projects.Add(project);
        }

        foreach (var path in _archivedProjectPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            ArchivedProjects.Add(new ProjectGroupViewModel(path)
            {
                IsArchived = true,
                IsExpanded = false,
            });
        }

        foreach (var chat in RecentChats.Where(item => item.IsArchived
                     && (item.WorkspacePath is null || !_archivedProjectPaths.Contains(item.WorkspacePath))))
        {
            ArchivedChats.Add(chat);
        }

        OnPropertyChanged(nameof(HasArchivedItems));
    }
}
