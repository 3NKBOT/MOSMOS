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
/// Slash command suggestions and command execution for the main window.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private void UpdateSlashSuggestions(string? text)
    {
        IReadOnlyList<SlashCommandDefinition> suggestions = _suppressSlashSuggestions || IsSending
            ? []
            : SlashCommandCatalog.Suggest(text);
        if (SlashSuggestions.SequenceEqual(suggestions))
        {
            return;
        }

        SlashSuggestions.Clear();
        foreach (var suggestion in suggestions)
        {
            SlashSuggestions.Add(suggestion);
        }

        OnPropertyChanged(nameof(HasSlashSuggestions));
    }

    public void AcceptSlashSuggestion(SlashCommandDefinition command)
    {
        if (command is null)
        {
            return;
        }

        InputText = $"/{command.Name} ";
    }

    public void DismissSlashSuggestions()
    {
        _suppressSlashSuggestions = true;
        if (SlashSuggestions.Count == 0)
        {
            return;
        }

        SlashSuggestions.Clear();
        OnPropertyChanged(nameof(HasSlashSuggestions));
    }

    private void SetComposerNotice(string message, bool isError)
    {
        IncludedFilesNoticeIsError = isError;
        IncludedFilesNotice = message;
    }

    private void NotifySlash(string message, bool isError)
    {
        SetComposerNotice(message, isError);
        SetStatus(message, isError);
    }

    private bool EnsureSlashIdle(string action)
    {
        if (!IsSending)
        {
            return true;
        }

        NotifySlash($"Wait for the current response to finish before you {action}.", isError: true);
        return false;
    }

    private bool RequireWorkspaceForSlash(string feature)
    {
        if (HasWorkspace)
        {
            return true;
        }

        NotifySlash($"Open a project folder before using {feature}.", isError: true);
        return false;
    }

    private void AppendSlashHelpMessage()
    {
        Messages.Add(new ChatMessageViewModel(
            ChatRole.Assistant,
            SlashCommandCatalog.FormatHelp(),
            DateTimeOffset.Now.ToString("HH:mm")));
        RequestChatScroll();
    }

    private async Task ExecuteSlashCommandAsync(SlashCommandParseResult parsed)
    {
        DismissSlashSuggestions();
        var command = parsed.Command;
        if (command is null)
        {
            NotifySlash($"Unknown slash command /{parsed.Name}. Type /help to see the available commands.", isError: true);
            return;
        }

        var argument = parsed.Argument.Trim();
        if (command.RequiresArgument && argument.Length == 0)
        {
            NotifySlash($"Usage: {command.Usage}", isError: true);
            return;
        }

        if (!command.AcceptsArgument && argument.Length > 0)
        {
            NotifySlash($"Usage: {command.Usage}", isError: true);
            return;
        }

        IncludedFilesNotice = string.Empty;
        switch (command.Name)
        {
            case "help":
                InputText = string.Empty;
                IncludedFilesNotice = string.Empty;
                AppendSlashHelpMessage();
                SetStatus("Slash command help added to the conversation.", isError: false);
                return;

            case "new":
            case "clear":
                if (!EnsureSlashIdle("start a new conversation"))
                {
                    return;
                }

                InputText = string.Empty;
                StartNewConversation();
                return;

            case "plan":
                InputText = string.Empty;
                IsPlanMode = true;
                NotifySlash(
                    HasWorkspace
                        ? "Plan mode on — the agent inspects read-only and proposes a plan without editing files or running commands."
                        : "Plan mode on — the agent can research with read-only web and desktop observation tools, without running commands or controlling apps.",
                    isError: false);
                return;

            case "build":
                InputText = string.Empty;
                IsPlanMode = false;
                NotifySlash(
                    HasWorkspace
                        ? "Build mode on — the agent can inspect and edit files, run builds/tests, and use approved tools."
                        : "Build mode on — the agent can use web, desktop, and approved-command tools.",
                    isError: false);
                return;

            case "trust":
                if (!EnsureSlashIdle("change workspace trust") || !RequireWorkspaceForSlash("workspace trust"))
                {
                    return;
                }

                var trust = !IsWorkspaceTrusted;
                if (!await SetWorkspaceTrustAsync(trust))
                {
                    SetComposerNotice(ChatStatus, isError: true);
                    return;
                }

                InputText = string.Empty;
                NotifySlash(
                    trust
                        ? "Workspace trusted. The agent may edit files and run approved commands here."
                        : "Workspace trust revoked. Tools are read-only until the workspace is trusted again.",
                    isError: false);
                return;

            case "access":
                if (!EnsureSlashIdle("change permission mode"))
                {
                    return;
                }

                InputText = string.Empty;
                IsFullAccess = !IsFullAccess;
                NotifySlash(
                    IsFullAccess
                        ? "Full access on — destructive tools run without approval prompts. Deny rules, protected files and workspace trust still apply."
                        : "Ask before destructive is on — destructive tools and commands require approval.",
                    isError: false);
                return;

            case "settings":
                InputText = string.Empty;
                IncludedFilesNotice = string.Empty;
                OpenSettings();
                return;

            case "files":
                if (!RequireWorkspaceForSlash("the files panel"))
                {
                    return;
                }

                InputText = string.Empty;
                if (IsWorkspacePanelOpen && _workspacePanel.SelectedTabIndex == 0)
                {
                    IsWorkspacePanelOpen = false;
                }
                else
                {
                    OpenWorkspacePanel(0);
                }

                return;

            case "search":
                if (!RequireWorkspaceForSlash("workspace search"))
                {
                    return;
                }

                _workspacePanel.SearchQuery = argument;
                _workspacePanel.SelectedTabIndex = 1;
                InputText = string.Empty;
                IsWorkspacePanelOpen = true;
                await _workspacePanel.RunSearchAsync();
                SetStatus(_workspacePanel.SearchStatus, isError: false);
                return;

            case "problems":
                if (!RequireWorkspaceForSlash("the Problems panel"))
                {
                    return;
                }

                InputText = string.Empty;
                if (IsWorkspacePanelOpen && _workspacePanel.SelectedTabIndex == 2)
                {
                    IsWorkspacePanelOpen = false;
                    return;
                }

                if (!OpenWorkspacePanel(2))
                {
                    return;
                }

                await _workspacePanel.RefreshProblemsAsync(forceRefresh: true);
                SetStatus(_workspacePanel.ProblemsStatus, isError: false);
                return;

            case "editor":
                if (!RequireWorkspaceForSlash("the source editor"))
                {
                    return;
                }

                InputText = string.Empty;
                OpenEditorRequested?.Invoke(this, ParseEditorTarget(argument));
                return;

            case "changes":
                if (!RequireWorkspaceForSlash("change history"))
                {
                    return;
                }

                InputText = string.Empty;
                ChangeHistoryRequested?.Invoke(this, EventArgs.Empty);
                return;

            case "checkpoints":
                if (!RequireWorkspaceForSlash("checkpoint history"))
                {
                    return;
                }

                InputText = string.Empty;
                CheckpointsRequested?.Invoke(this, EventArgs.Empty);
                return;

            case "memory":
                if (!RequireWorkspaceForSlash("project memory"))
                {
                    return;
                }

                InputText = string.Empty;
                ContextMemoryRequested?.Invoke(this, EventArgs.Empty);
                return;

            case "include":
                if (!EnsureSlashIdle("attach files"))
                {
                    return;
                }

                InputText = string.Empty;
                await IncludePathsAsync([UnquoteSlashArgument(argument)]);
                return;

            case "compact":
                if (!EnsureSlashIdle("compact the conversation"))
                {
                    return;
                }

                InputText = string.Empty;
                await CompactConversationAsync(argument);
                return;
        }
    }

    internal static string UnquoteSlashArgument(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length >= 2
            && ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
        {
            return trimmed[1..^1].Trim();
        }

        return trimmed;
    }

    internal static WorkspaceOpenRequest ParseEditorTarget(string argument)
    {
        var text = UnquoteSlashArgument(argument);
        if (text.Length == 0)
        {
            return new WorkspaceOpenRequest();
        }

        var colon = text.LastIndexOf(':');
        if (colon > 0
            && int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var line)
            && line > 0)
        {
            return new WorkspaceOpenRequest(text[..colon].Replace('\\', '/'), line);
        }

        return new WorkspaceOpenRequest(text.Replace('\\', '/'));
    }

}
