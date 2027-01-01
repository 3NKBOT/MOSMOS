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
/// Workspace panel, file/snippet previews and image preview actions for the main window.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private void OnPanelOpenFileRequested(object? sender, WorkspaceOpenRequest request) =>
        OpenEditorRequested?.Invoke(this, request);

    private void OnPanelAttachFileRequested(object? sender, string relativePath) =>
        _ = IncludeDroppedPathsAsync([relativePath]);

    public void OpenSnippetPreview(CodePreviewRequest request)
    {
        if (request is null)
        {
            return;
        }

        FocusCodePreviewTab();
        _codePreview.OpenSnippet(request.Code, request.Language, request.Title);
    }

    public async Task OpenFilePreviewAsync(FileReference reference)
    {
        reference = ResolveWorkspaceFileReference(reference);

        if (reference.IsImage)
        {
            await TryOpenImageFilePreviewAsync(reference.Path);
            return;
        }

        FocusCodePreviewTab();
        await _codePreview.OpenFileAsync(_workspacePath, reference);
    }

    private FileReference ResolveWorkspaceFileReference(FileReference reference)
    {
        if (string.IsNullOrWhiteSpace(_workspacePath) || string.IsNullOrWhiteSpace(reference.Path))
        {
            return reference;
        }

        try
        {
            var resolved = WorkspaceFileLocator.FindRelativePath(_workspacePath, reference.Path);
            return string.IsNullOrWhiteSpace(resolved) ? reference : reference with { Path = resolved };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.LogDebug(ex, "Workspace lookup for preview path {Path} failed.", reference.Path);
            return reference;
        }
    }

    public void OpenImagePreview(ChatImageViewModel image)
    {
        PreviewImage = image;
        IsImagePreviewOpen = image is not null;
    }

    public void CloseImagePreview()
    {
        IsImagePreviewOpen = false;
        PreviewImage = null;
    }

    private void ToggleCodePreview()
    {
        if (IsSidePanelOpen && SelectedSidePanelTab == 0)
        {
            CloseSidePanel();
        }
        else
        {
            ShowCodePreviewTab();
        }
    }

    public void ShowBrowserTab()
    {
        SelectedSidePanelTab = 1;
        IsSidePanelOpen = true;
    }

    private void ShowCodePreviewTab()
    {
        SelectedSidePanelTab = 0;
        IsSidePanelOpen = true;
        if (!_codePreview.IsOpen)
        {
            _codePreview.OpenEmpty();
        }
    }

    private void FocusCodePreviewTab()
    {
        SelectedSidePanelTab = 0;
        IsSidePanelOpen = true;
    }

    private void CloseSidePanel()
    {
        _codePreview.Close();
        IsSidePanelOpen = false;
    }

    private async Task TryOpenImageFilePreviewAsync(string path)
    {
        if (!ExternalAttachmentLoader.TryResolvePath(_workspacePath, path, out var fullPath, out var resolveError))
        {
            SetStatus($"'{path}' {resolveError}.", isError: true);
            return;
        }

        var load = _workspacePath is not null && ExternalAttachmentLoader.IsInsideWorkspace(_workspacePath, fullPath)
            ? await WorkspaceImageLoader.LoadAsync(_workspacePath, fullPath)
            : await ExternalAttachmentLoader.LoadImageAsync(fullPath);
        if (!load.Success || load.Image is null)
        {
            SetStatus(load.ErrorMessage ?? $"'{path}' could not be previewed.", isError: true);
            return;
        }

        var preview = ChatImageViewModel.TryCreate(load.Image, load.FullPath);
        if (preview is null)
        {
            SetStatus($"'{path}' could not be decoded for preview.", isError: true);
            return;
        }

        OpenImagePreview(preview);
    }

    private async Task RestoreMessageImagesAsync(ChatMessageViewModel message, IReadOnlyList<string> paths)
    {
        var workspace = _workspacePath;
        foreach (var path in paths)
        {
            if (!FileReference.LooksLikeImage(path))
            {
                continue;
            }

            try
            {
                if (!ExternalAttachmentLoader.TryResolvePath(workspace, path, out var fullPath, out _))
                {
                    continue;
                }

                var isExternal = workspace is null || !ExternalAttachmentLoader.IsInsideWorkspace(workspace, fullPath);
                var load = isExternal
                    ? await ExternalAttachmentLoader.LoadImageAsync(fullPath)
                    : await WorkspaceImageLoader.LoadAsync(workspace!, fullPath);
                if (load.Success && load.Image is not null)
                {
                    message.AddImage(load.Image, load.FullPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                _logger.LogDebug(ex, "Restoring a chat image preview failed for {Path}.", path);
            }
        }
    }

    private void ToggleWorkspacePanel()
    {
        if (!HasWorkspace)
        {
            NotifySlash("Open a project folder to browse workspace files, search or problems.", isError: true);
            return;
        }

        IsWorkspacePanelOpen = !IsWorkspacePanelOpen;
    }

    private bool OpenWorkspacePanel(int tabIndex)
    {
        if (!HasWorkspace)
        {
            NotifySlash("Open a project folder before using the workspace panel.", isError: true);
            return false;
        }

        _workspacePanel.SelectedTabIndex = tabIndex;
        IsWorkspacePanelOpen = true;
        StartWorkspacePanelLoad();
        return true;
    }

    private void StartWorkspacePanelLoad()
    {
        _ = EnsureWorkspacePanelLoadedSafeAsync();
    }

    private async Task EnsureWorkspacePanelLoadedSafeAsync()
    {
        try
        {
            await _workspacePanel.EnsureActiveTabLoadedAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Loading workspace panel content failed.");
        }
    }

}
