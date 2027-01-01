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
/// Workspace selection, cancellation, selection persistence and settings lifecycle for the main window.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private async Task ChooseWorkspaceAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select a workspace folder for MOSMOS",
            Multiselect = false,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var normalized = NormalizeExistingDirectory(dialog.FolderName);
        if (normalized is null)
        {
            SetStatus("The selected folder is not available.", isError: true);
            return;
        }

        _projectPaths.Add(normalized);
        _archivedProjectPaths.RemoveWhere(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase));
        SaveProjects();
        RebuildProjects();
        var project = Projects.First(item => string.Equals(item.Path, normalized, StringComparison.OrdinalIgnoreCase));
        await ActivateProjectAsync(project, false);
    }

    private async Task ActivateProjectAsync(ProjectGroupViewModel project, bool newChat)
    {
        if (IsSending) return;
        var path = project.Path is null ? null : NormalizeExistingDirectory(project.Path);
        if (project.Path is not null && path is null)
        {
            SetStatus("This project folder is unavailable.", isError: true);
            return;
        }

        var changed = !string.Equals(WorkspacePath, path, StringComparison.OrdinalIgnoreCase);
        ApplyWorkspacePath(path);
        project.IsExpanded = newChat || changed || !project.IsExpanded;
        if (newChat || changed) StartNewConversation();
        if (newChat) PersistActiveConversation(allowEmpty: true);
        if (!changed) return;
        try
        {
            await _settingsService.SaveAsync(current => current with { WorkspacePath = path });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the selected project.");
            SetStatus("The project is open, but its selection could not be saved.", isError: true);
        }
    }

    private bool SaveProjects()
    {
        try
        {
            _chatHistoryStore.SaveProjects(_projectPaths.OrderBy(path => path));
            _chatHistoryStore.SaveArchivedProjects(_archivedProjectPaths.OrderBy(path => path));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not save projects.");
            SetStatus("The project list could not be saved.", isError: true);
            return false;
        }
    }

    private async Task ClearWorkspaceAsync()
    {
        if (!HasWorkspace)
        {
            return;
        }

        ApplyWorkspacePath(null);
        ResetAgentPanel();
        _logger.LogInformation("Workspace disconnected. General chat is active.");

        try
        {
            await _settingsService.SaveAsync(current => current with { WorkspacePath = null });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not clear the saved workspace path.");
        }
    }

    private void ApplyWorkspacePath(string? path)
    {
        if (string.Equals(_workspacePath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _workspacePath = path;
        _codePreview.Close();
        _sessionCommandApprovals.Clear();
        _workspacePanel.SetWorkspace(path);
        if (path is null)
        {
            IsWorkspacePanelOpen = false;
        }
        else if (IsWorkspacePanelOpen)
        {
            StartWorkspacePanelLoad();
        }

        foreach (var project in Projects)
            project.IsActive = string.Equals(project.Path, path, StringComparison.OrdinalIgnoreCase);
        OnPropertyChanged(nameof(WorkspacePath));
        OnPropertyChanged(nameof(WorkspaceChangeRoot));
        OnPropertyChanged(nameof(HasWorkspace));
        OnPropertyChanged(nameof(HasNoWorkspace));
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(WorkspaceDisplayPath));
        OnPropertyChanged(nameof(WorkspaceModeLabel));
        OnPropertyChanged(nameof(WorkspaceToolsStatus));
        OnPropertyChanged(nameof(IsWorkspaceTrusted));
        OnPropertyChanged(nameof(ChatHeaderLabel));
        OnPropertyChanged(nameof(ChatEmptyDescription));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(PlanModeTooltip));
        OnPropertyChanged(nameof(BuildModeTooltip));
        OnPropertyChanged(nameof(IsAgentRunning));
        ClearProjectPlan();
        ClearIncludedFiles();
        RefreshSkills();
        RaiseCommandStates();
    }

    private void ClearIncludedFiles()
    {
        if (IncludedFiles.Count > 0)
        {
            IncludedFiles.Clear();
        }

        if (IncludedImages.Count > 0)
        {
            IncludedImages.Clear();
        }

        IncludedFilesNotice = string.Empty;
    }

    private void ResetAgentPanel()
    {
        if (IsSending)
        {
            return;
        }

        _activeAgentContext = null;
        ClearProjectPlan();
        IterationCount = 0;
        AgentStep = "Idle — send a task to let the agent work.";
    }

    internal static string? NormalizeExistingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                return null;
            }

            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return Directory.Exists(fullPath) ? fullPath : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    private void Cancel()
    {
        var cts = _sendCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        try
        {
            cts.Cancel();
            SetStatus("Cancelling…", isError: false);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "Cancellation was requested after the request had already completed.");
        }
    }

    private void CancelRunningCommand()
    {
        var cts = _activeCommandCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        try
        {
            cts.Cancel();
            SetStatus("Cancelling running command…", isError: false);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "Command cancellation was requested after the command had already completed.");
        }
    }

    private async Task PersistPlanModeAsync(bool planMode)
    {
        try
        {
            await _settingsService.SaveAsync(current => current with { PlanMode = planMode });
            _logger.LogInformation("Agent mode saved: {Mode}.", planMode ? "plan" : "build");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the agent mode.");
            SetStatus("The agent mode changed, but it could not be saved.", isError: true);
        }
    }

    private async Task PersistFullAccessAsync(bool fullAccess)
    {
        try
        {
            await _settingsService.SaveAsync(current => current with { FullAccess = fullAccess });
            _logger.LogInformation("Access permission mode saved: {Mode}.", fullAccess ? "full access" : "ask first");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the access permission mode.");
            SetStatus("The access permission mode changed, but it could not be saved.", isError: true);
        }
    }

    private async Task PersistSelectionAsync(ModelDescriptor model)
    {
        try
        {
            await _settingsService.SaveAsync(current => current with
            {
                SelectedProviderId = model.ProviderId,
                SelectedModelId = model.ModelId,
            });
            _logger.LogInformation("Default model selection saved: {ProviderId}/{ModelId}.", model.ProviderId, model.ModelId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the model selection {ProviderId}/{ModelId}.", model.ProviderId, model.ModelId);
        }
    }

    private async Task TryAutoDetectLocalProvidersAsync()
    {
        if (!_settingsService.Current.AutoDetectLocalProviders)
        {
            return;
        }

        try
        {
            var result = await _localProviderDetector.ScanAsync(applyChanges: true);
            if (result.SettingsChanged)
            {
                OnPropertyChanged(nameof(MaxIterations));
                _logger.LogInformation(
                    "Local AI auto-detection changed provider availability: {Summary}",
                    string.Join(
                        ", ",
                        result.Statuses.Select(status => status.IsDetected
                            ? $"{status.DisplayName} running ({status.ModelCount} model(s))"
                            : $"{status.DisplayName} not detected")));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local AI auto-detection failed; using the saved provider settings.");
        }
    }

    private void OpenSettings()
    {
        Settings.LoadFromCurrent();
        IsSettingsOpen = true;
        _ = Settings.ScanLocalEnginesAsync();
    }

    private void CloseSettings()
    {
        if (!IsSettingsOpen)
        {
            return;
        }

        Settings.CancelAppearancePreview();
        IsSettingsOpen = false;
    }

    private async void OnSettingsSaved(object? sender, EventArgs e)
    {
        try
        {
            IsSettingsOpen = false;
            _sessionCommandApprovals.Clear();
            OnPropertyChanged(nameof(MaxIterations));
            NotifyWorkspaceTrustChanged();
            ApplySettingsToActiveAgentRun();
            _logger.LogInformation("Settings saved.");
            if (IsSending)
            {
                _refreshModelsAfterRun = true;
                return;
            }

            await RefreshModelsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Applying saved settings failed.");
            SetStatus($"Settings were saved, but models could not be refreshed: {ex.Message}", isError: true);
        }
    }

    private void ApplySettingsToActiveAgentRun()
    {
        var context = _activeAgentContext;
        if (context is null)
        {
            return;
        }

        context.PermissionPolicy = ToolPermissionPolicy.FromSettings(
            _settingsService.Current,
            readOnly: _activePlanMode,
            workspaceTrusted: context.GeneralChat || IsWorkspaceTrusted,
            requireTrustedWorkspace: true);
    }

    private void RefreshModelsAfterRunIfRequested()
    {
        if (!_refreshModelsAfterRun)
        {
            return;
        }

        _refreshModelsAfterRun = false;
        _ = RefreshModelsAsync();
    }
}
