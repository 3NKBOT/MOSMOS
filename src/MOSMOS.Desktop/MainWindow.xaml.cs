using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using MOSMOS.Context;
using MOSMOS.Desktop.ViewModels;
using MOSMOS.Tools.Changes;
using MOSMOS.Tools.Checkpoints;
using MOSMOS.Tools.Editing;
using MOSMOS.Core.Abstractions;
using Microsoft.Extensions.Logging;
using System.IO;
using System.Diagnostics;
using MOSMOS.Core.Text;
using MOSMOS.Infrastructure.Configuration;

namespace MOSMOS.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ILogger<MainWindow> _logger;
    private readonly IWorkspaceChangeManager _changes;
    private readonly IWorkspaceCheckpointService _checkpoints;
    private readonly WorkspaceEditingService _editing;
    private readonly UnsavedBufferRegistry _buffers;
    private readonly ProjectContextService _projectContext;
    private readonly ISettingsService _settings;
    private readonly ILogger<ContextMemoryWindow> _contextMemoryLogger;
    private readonly MOSMOSPaths _paths;
    private readonly ILogger<BrowserWindow> _browserLogger;
    private BrowserWindow? _browserWindow;
    private WorkspaceEditorWindow? _editorWindow;
    private string? _editorWindowRoot;
    private ChangeInspectorWindow? _changeInspectorWindow;
    private string? _changeInspectorRoot;
    private CheckpointHistoryWindow? _checkpointWindow;
    private string? _checkpointWindowRoot;
    private ContextMemoryWindow? _contextMemoryWindow;
    private string? _contextMemoryRoot;
    private string? _contextMemorySession;
    private ScrollViewer? _chatScrollViewer;
    private bool _followChat = true;
    private bool _chatScrollPending;

    public MainWindow(MainViewModel viewModel, ILogger<MainWindow> logger, IWorkspaceChangeManager changes,
        IWorkspaceCheckpointService checkpoints, WorkspaceEditingService editing, UnsavedBufferRegistry buffers,
        ProjectContextService projectContext, ISettingsService settingsService, ILogger<ContextMemoryWindow> contextMemoryLogger,
        MOSMOSPaths paths, ILogger<BrowserWindow> browserLogger)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _changes = changes;
        _checkpoints = checkpoints;
        _editing = editing;
        _buffers = buffers;
        _projectContext = projectContext;
        _settings = settingsService;
        _contextMemoryLogger = contextMemoryLogger;
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _browserLogger = browserLogger ?? throw new ArgumentNullException(nameof(browserLogger));

        InitializeComponent();
        DataContext = _viewModel;
        AddHandler(ChatTextBlock.FileLinkClickedEvent, new RoutedEventHandler(OnChatFileLinkClicked));
        AddHandler(ChatTextBlock.CodePreviewRequestedEvent, new RoutedEventHandler(OnCodePreviewRequested));

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;

        // Restore window position and state
        var appSettings = _settings.Current;
        if (appSettings.WindowWidth.HasValue && appSettings.WindowWidth.Value > 100)
            Width = appSettings.WindowWidth.Value;
        if (appSettings.WindowHeight.HasValue && appSettings.WindowHeight.Value > 100)
            Height = appSettings.WindowHeight.Value;
        if (appSettings.WindowLeft.HasValue && appSettings.WindowTop.HasValue)
        {
            var left = appSettings.WindowLeft.Value;
            var top = appSettings.WindowTop.Value;
            // Verify left/top are within visible screen bounds
            var virtualWidth = SystemParameters.VirtualScreenWidth;
            var virtualHeight = SystemParameters.VirtualScreenHeight;
            if (left >= SystemParameters.VirtualScreenLeft - Width + 100 &&
                left <= SystemParameters.VirtualScreenLeft + virtualWidth - 100 &&
                top >= SystemParameters.VirtualScreenTop - Height + 100 &&
                top <= SystemParameters.VirtualScreenTop + virtualHeight - 100)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }
        if (appSettings.WindowState == "Maximized")
        {
            WindowState = WindowState.Maximized;
        }
        _viewModel.ChatScrollRequested += OnChatScrollRequested;
        _viewModel.ChangeReviewRequested += OnChangeReviewRequested;
        _viewModel.OpenEditorRequested += OnOpenEditorRequested;
        _viewModel.ChangeHistoryRequested += OnChangeHistoryRequested;
        _viewModel.CheckpointsRequested += OnCheckpointsRequested;
        _viewModel.ContextMemoryRequested += OnContextMemoryRequested;
        _viewModel.QuestionFocusRequested += OnQuestionFocusRequested;
    }

    private void OpenEditor(object sender, RoutedEventArgs e) => OpenEditorAt(null);

    private void DropdownButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.DataContext = button.DataContext;
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Top;
            menu.HorizontalOffset = 0;
            menu.VerticalOffset = -4;
            menu.IsOpen = true;
        }
    }

    private void ExplorerOptionsClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
        {
            return;
        }

        menu.DataContext = button.DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 2;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void ExplorerMenuItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string action } item)
        {
            return;
        }

        var menu = item.Parent as ContextMenu
            ?? ItemsControl.ItemsControlFromItemContainer(item) as ContextMenu;
        var parameter = (menu?.PlacementTarget as FrameworkElement)?.DataContext;
        if (parameter is null)
        {
            return;
        }

        ICommand? command = action switch
        {
            "open-chat" => _viewModel.OpenConversationCommand,
            "new-project-chat" => _viewModel.NewProjectChatCommand,
            "archive-chat" => _viewModel.ArchiveConversationCommand,
            "delete-chat" => _viewModel.DeleteConversationCommand,
            "archive-project" => _viewModel.ArchiveProjectCommand,
            "delete-project" => _viewModel.DeleteProjectCommand,
            _ => null,
        };
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }

        e.Handled = true;
    }

    private void ChangeOptionsClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
        {
            return;
        }

        menu.DataContext = button.DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 2;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void ChangeMenuItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string action } item)
        {
            return;
        }

        var menu = item.Parent as ContextMenu
            ?? ItemsControl.ItemsControlFromItemContainer(item) as ContextMenu;
        var parameter = (menu?.PlacementTarget as FrameworkElement)?.DataContext;
        if (parameter is not ChangeReviewItemViewModel change)
        {
            return;
        }

        switch (action)
        {
            case "copy-diff":
                if (!string.IsNullOrEmpty(change.DiffText))
                {
                    try
                    {
                        Clipboard.SetText(change.DiffText);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not copy the diff to the clipboard.");
                    }
                }

                break;
            case "open-diff":
                if (_viewModel.ReviewChangeCommand.CanExecute(change))
                {
                    _viewModel.ReviewChangeCommand.Execute(change);
                }

                break;
            case "undo-change":
                if (_viewModel.UndoChangeCommand.CanExecute(change))
                {
                    _viewModel.UndoChangeCommand.Execute(change);
                }

                break;
        }

        e.Handled = true;
    }

    private void OnOpenEditorRequested(object? sender, WorkspaceOpenRequest request) => OpenEditorAt(request);

    private async void OnChatFileLinkClicked(object sender, RoutedEventArgs e)
    {
        if (e is not FileLinkClickedEventArgs args)
        {
            return;
        }

        try
        {
            var path = args.Reference.Path;
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
            else if (File.Exists(path))
            {
                var extension = Path.GetExtension(path).TrimStart('.');
                if (FileReference.KnownExtensionPattern.Contains(extension, StringComparison.OrdinalIgnoreCase))
                {
                    await _viewModel.OpenFilePreviewAsync(args.Reference);
                }
                else
                {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
            }
            else
            {
                await _viewModel.OpenFilePreviewAsync(args.Reference);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Opening the preview for {Path} failed.", args.Reference.Path);
        }
    }

    private void OnCodePreviewRequested(object sender, RoutedEventArgs e)
    {
        if (e is CodePreviewRequestedEventArgs args)
        {
            _viewModel.OpenSnippetPreview(args.Request);
        }
    }

    private void PreviewPanelOpenEditorRequested(object? sender, EventArgs e)
    {
        if (_viewModel.CodePreview is { CanOpenEditor: true, FilePath: { Length: > 0 } path } preview)
        {
            OpenEditorAt(new WorkspaceOpenRequest(path, preview.HighlightLine));
        }
    }

    private void OpenBrowserClick(object sender, RoutedEventArgs e) => OpenBrowser(null);

    private void PreviewPanelOpenInBrowserRequested(object? sender, EventArgs e)
    {
        if (_viewModel.CodePreview is { IsHtmlFile: true, FullPath: { Length: > 0 } path })
        {
            OpenBrowser(path);
        }
    }

    private void OpenBrowser(string? target)
    {
        try
        {
            if (_browserWindow is not null)
            {
                _browserWindow.UpdateWorkspaceRoot(_viewModel.WorkspacePath);
                if (_browserWindow.WindowState == WindowState.Minimized)
                {
                    _browserWindow.WindowState = WindowState.Normal;
                }

                _browserWindow.Activate();
                if (!string.IsNullOrWhiteSpace(target))
                {
                    _browserWindow.OpenTarget(target);
                }

                return;
            }

            var window = new BrowserWindow(_paths, _browserLogger, _viewModel.WorkspacePath) { Owner = this };
            if (!string.IsNullOrWhiteSpace(target))
            {
                window.OpenTarget(target);
            }

            _browserWindow = window;
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_browserWindow, window))
                {
                    _browserWindow = null;
                }
            };
            window.Show();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Opening the built-in browser failed.");
        }
    }

    private void WindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.IsImagePreviewOpen)
        {
            _viewModel.CloseImagePreview();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _viewModel.IsQuestionPending)
        {
            if (_viewModel.SkipQuestionCommand.CanExecute(null))
            {
                _viewModel.SkipQuestionCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void OnQuestionFocusRequested(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_viewModel.IsQuestionPending)
            {
                return;
            }

            QuestionAnswerBox.Focus();
            QuestionAnswerBox.CaretIndex = QuestionAnswerBox.Text.Length;
        }));
    }

    private void QuestionAnswerBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None)
        {
            return;
        }

        e.Handled = true;
        if (_viewModel.SubmitQuestionAnswerCommand.CanExecute(null))
        {
            _viewModel.SubmitQuestionAnswerCommand.Execute(null);
        }
    }

    private void QuestionPanelIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (QuestionPanel.IsVisible || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (IsActive && ChatInput.IsVisible)
            {
                ChatInput.Focus();
            }
        }));
    }

    private void OpenEditorAt(WorkspaceOpenRequest? request)
    {
        if (_viewModel.WorkspacePath is not { } root)
        {
            return;
        }

        if (_editorWindow is not null)
        {
            if (string.Equals(_editorWindowRoot, root, StringComparison.OrdinalIgnoreCase))
            {
                if (_editorWindow.WindowState == WindowState.Minimized)
                {
                    _editorWindow.WindowState = WindowState.Normal;
                }

                _editorWindow.Activate();
                if (!string.IsNullOrWhiteSpace(request?.RelativePath))
                {
                    _ = OpenEditorFileSafeAsync(_editorWindow, request.RelativePath!, request.Line);
                }

                return;
            }

            _editorWindow.Close();
            if (_editorWindow is not null)
            {
                return;
            }
        }

        var editor = new WorkspaceEditorWindow(_editing, _buffers, root, request?.RelativePath, request?.Line) { Owner = this };
        _editorWindow = editor;
        _editorWindowRoot = root;
        editor.Closed += (_, _) =>
        {
            if (ReferenceEquals(_editorWindow, editor))
            {
                _editorWindow = null;
                _editorWindowRoot = null;
            }
        };
        editor.Show();
    }

    private async Task OpenEditorFileSafeAsync(WorkspaceEditorWindow editor, string relativePath, int? line)
    {
        try
        {
            await editor.OpenFileAsync(relativePath, line);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Opening {Path} in the source editor failed.", relativePath);
        }
    }

    private void OpenChanges(object sender, RoutedEventArgs e) => OpenChangeInspector(null);

    private void OnChangeReviewRequested(object? sender, string changeId) => OpenChangeInspector(changeId);

    private void OnChangeHistoryRequested(object? sender, EventArgs e) => OpenChangeInspector(null);

    private void OpenCheckpoints(object sender, RoutedEventArgs e) => OpenCheckpointHistory();

    private void OnCheckpointsRequested(object? sender, EventArgs e) => OpenCheckpointHistory();

    private void OpenCheckpointHistory()
    {
        if (_viewModel.WorkspacePath is not { } root)
        {
            return;
        }

        if (_checkpointWindow is not null)
        {
            if (string.Equals(_checkpointWindowRoot, root, StringComparison.OrdinalIgnoreCase))
            {
                if (_checkpointWindow.WindowState == WindowState.Minimized)
                {
                    _checkpointWindow.WindowState = WindowState.Normal;
                }

                _checkpointWindow.Activate();
                return;
            }

            _checkpointWindow.Close();
        }

        var window = new CheckpointHistoryWindow(_checkpoints, root) { Owner = this };
        _checkpointWindow = window;
        _checkpointWindowRoot = root;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_checkpointWindow, window))
            {
                _checkpointWindow = null;
                _checkpointWindowRoot = null;
            }
        };
        window.Show();
    }

    private void OpenChangeInspector(string? focusChangeId)
    {
        var root = _viewModel.WorkspaceChangeRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        if (_changeInspectorWindow is not null)
        {
            if (string.Equals(_changeInspectorRoot, root, StringComparison.OrdinalIgnoreCase))
            {
                if (_changeInspectorWindow.WindowState == WindowState.Minimized)
                {
                    _changeInspectorWindow.WindowState = WindowState.Normal;
                }

                _changeInspectorWindow.FocusChange(focusChangeId);
                _changeInspectorWindow.Activate();
                return;
            }

            _changeInspectorWindow.Close();
        }

        var inspector = new ChangeInspectorWindow(_changes, root, focusChangeId, canOpenInEditor: _viewModel.WorkspacePath is not null) { Owner = this };
        _changeInspectorWindow = inspector;
        _changeInspectorRoot = root;
        inspector.OpenInEditorRequested += OnChangeInspectorOpenInEditor;
        inspector.Closed += (_, _) =>
        {
            inspector.OpenInEditorRequested -= OnChangeInspectorOpenInEditor;
            if (ReferenceEquals(_changeInspectorWindow, inspector))
            {
                _changeInspectorWindow = null;
                _changeInspectorRoot = null;
            }
        };
        inspector.Show();
    }

    private void OnChangeInspectorOpenInEditor(object? sender, string relativePath)
    {
        OpenEditorAt(new WorkspaceOpenRequest(relativePath));
    }

    private void OpenContextMemory(object sender, RoutedEventArgs e) => OpenContextMemoryWindow();

    private void OnContextMemoryRequested(object? sender, EventArgs e) => OpenContextMemoryWindow();

    private void OpenContextMemoryWindow()
    {
        if (_viewModel.WorkspacePath is not { } root)
        {
            return;
        }

        var session = _viewModel.ActiveConversationId;
        if (_contextMemoryWindow is not null)
        {
            if (string.Equals(_contextMemoryRoot, root, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_contextMemorySession, session, StringComparison.OrdinalIgnoreCase))
            {
                if (_contextMemoryWindow.WindowState == WindowState.Minimized)
                {
                    _contextMemoryWindow.WindowState = WindowState.Normal;
                }

                _contextMemoryWindow.Activate();
                return;
            }

            _contextMemoryWindow.Close();
            if (_contextMemoryWindow is not null)
            {
                return;
            }
        }

        var window = new ContextMemoryWindow(
            _projectContext,
            _settings,
            root,
            session,
            _viewModel.CurrentProjectGoal,
            _contextMemoryLogger) { Owner = this };
        _contextMemoryWindow = window;
        _contextMemoryRoot = root;
        _contextMemorySession = session;
        window.PlansChanged += OnContextMemoryPlansChanged;
        window.Closed += (_, _) =>
        {
            window.PlansChanged -= OnContextMemoryPlansChanged;
            if (ReferenceEquals(_contextMemoryWindow, window))
            {
                _contextMemoryWindow = null;
                _contextMemoryRoot = null;
                _contextMemorySession = null;
            }
        };
        window.Show();
    }

    private async void OnContextMemoryPlansChanged(object? sender, EventArgs e)
    {
        try
        {
            await _viewModel.ReloadProjectPlanAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reloading the project task plan failed.");
        }
    }

    private void WindowPreviewDragOver(object sender, DragEventArgs e)
    {
        var hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = hasFiles
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        FileDropOverlay.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void WindowPreviewDragLeave(object sender, DragEventArgs e)
    {
        FileDropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void WindowPreviewDrop(object sender, DragEventArgs e)
    {
        FileDropOverlay.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files)
        {
            return;
        }

        if (_viewModel.IsSettingsOpen)
        {
            return;
        }

        try
        {
            await _viewModel.IncludeDroppedPathsAsync(files);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Attaching dropped files failed.");
        }
    }

    private void ChatInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel.SlashSuggestions.Count == 0)
        {
            return;
        }

        if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            _viewModel.AcceptSlashSuggestion(_viewModel.SlashSuggestions[0]);
            ChatInput.Focus();
            ChatInput.CaretIndex = ChatInput.Text.Length;
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.DismissSlashSuggestions();
        }
    }

    private void OnSettingsOverlaySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SettingsOverlay.ActualWidth <= 0 || SettingsOverlay.ActualHeight <= 0)
        {
            return;
        }

        var scale = Math.Max(0.5, Services.ThemeService.CurrentScale);
        var maxWidth = Math.Max(280.0, (SettingsOverlay.ActualWidth - 28.0) / scale);
        var maxHeight = Math.Max(240.0, (SettingsOverlay.ActualHeight - 28.0) / scale);
        SettingsSheetFrame.MinWidth = Math.Min(560.0, maxWidth);
        SettingsSheetFrame.MinHeight = Math.Min(380.0, maxHeight);

        var width = double.IsNaN(SettingsSheetFrame.Width) ? SettingsSheetFrame.ActualWidth : SettingsSheetFrame.Width;
        var height = double.IsNaN(SettingsSheetFrame.Height) ? SettingsSheetFrame.ActualHeight : SettingsSheetFrame.Height;
        if (width > maxWidth)
        {
            SettingsSheetFrame.Width = maxWidth;
        }

        if (height > maxHeight)
        {
            SettingsSheetFrame.Height = maxHeight;
        }
    }

    private void OnSettingsResizeDragDelta(object sender, DragDeltaEventArgs e)
    {
        var direction = (sender as FrameworkElement)?.Tag as string;
        var scale = Math.Max(0.5, Services.ThemeService.CurrentScale);
        var maxWidth = Math.Max(280.0, (SettingsOverlay.ActualWidth - 28.0) / scale);
        var maxHeight = Math.Max(240.0, (SettingsOverlay.ActualHeight - 28.0) / scale);
        SettingsSheetFrame.MinWidth = Math.Min(560.0, maxWidth);
        SettingsSheetFrame.MinHeight = Math.Min(380.0, maxHeight);

        if (direction is "Width" or "Both")
        {
            var width = double.IsNaN(SettingsSheetFrame.Width) ? SettingsSheetFrame.ActualWidth : SettingsSheetFrame.Width;
            SettingsSheetFrame.Width = Math.Clamp(width + (e.HorizontalChange / scale), SettingsSheetFrame.MinWidth, maxWidth);
        }

        if (direction is "Height" or "Both")
        {
            var height = double.IsNaN(SettingsSheetFrame.Height) ? SettingsSheetFrame.ActualHeight : SettingsSheetFrame.Height;
            SettingsSheetFrame.Height = Math.Clamp(height + (e.VerticalChange / scale), SettingsSheetFrame.MinHeight, maxHeight);
        }
    }

    private double _panelResizeStartX;
    private double _panelResizeStartWidth;

    private void OnPanelResizeDragStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is not Thumb { Tag: string tag })
        {
            return;
        }

        _panelResizeStartX = Mouse.GetPosition(ShellGrid).X;
        _panelResizeStartWidth = tag switch
        {
            "Sidebar" => LeftSidebarBorder.Width,
            "Workspace" => WorkspacePanelBorder.Width,
            "Preview" => CodePreviewPanelBorder.Width,
            _ => 0
        };
    }

    private void OnPanelResizeDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb { Tag: string tag })
        {
            return;
        }

        var dx = Mouse.GetPosition(ShellGrid).X - _panelResizeStartX;
        var otherPanelsWidth = OpenSidePanelsWidth(except: tag);
        var available = ShellGrid.ActualWidth > 0 ? ShellGrid.ActualWidth : 1200;
        var maxForTarget = Math.Max(240.0, available - otherPanelsWidth - 380.0);

        switch (tag)
        {
            case "Sidebar":
                LeftSidebarBorder.Width = Math.Clamp(_panelResizeStartWidth + dx, 190.0, Math.Min(520.0, maxForTarget));
                break;
            case "Workspace":
                WorkspacePanelBorder.Width = Math.Clamp(_panelResizeStartWidth + dx, 230.0, Math.Min(680.0, maxForTarget));
                break;
            case "Preview":
                CodePreviewPanelBorder.Width = Math.Clamp(_panelResizeStartWidth - dx, 320.0, Math.Min(920.0, maxForTarget));
                break;
        }
    }

    private double OpenSidePanelsWidth(string? except)
    {
        double total = 0;
        if (except != "Sidebar" && LeftSidebarBorder.Visibility == Visibility.Visible)
        {
            total += LeftSidebarBorder.Width;
        }
        if (except != "Workspace" && WorkspacePanelBorder.Visibility == Visibility.Visible)
        {
            total += WorkspacePanelBorder.Width;
        }
        if (except != "Preview" && CodePreviewPanelBorder.Visibility == Visibility.Visible)
        {
            total += CodePreviewPanelBorder.Width;
        }
        return total;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        try
        {
            await _viewModel.InitializeAsync();
            ChatInput.Focus();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Main window initialization failed.");
            MessageBox.Show(
                this,
                $"MOSMOS could not finish initializing.\n\n{ex.Message}",
                "MOSMOS",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        try
        {
            var winState = WindowState == WindowState.Maximized ? "Maximized" : "Normal";
            var left = WindowState == WindowState.Normal ? Left : RestoreBounds.Left;
            var top = WindowState == WindowState.Normal ? Top : RestoreBounds.Top;
            var width = WindowState == WindowState.Normal ? Width : RestoreBounds.Width;
            var height = WindowState == WindowState.Normal ? Height : RestoreBounds.Height;

            _ = _settings.SaveAsync(s => s with
            {
                WindowLeft = left,
                WindowTop = top,
                WindowWidth = width,
                WindowHeight = height,
                WindowState = winState
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save window state.");
        }

        _viewModel.ChatScrollRequested -= OnChatScrollRequested;
        _viewModel.ChangeReviewRequested -= OnChangeReviewRequested;
        _viewModel.OpenEditorRequested -= OnOpenEditorRequested;
        _viewModel.ChangeHistoryRequested -= OnChangeHistoryRequested;
        _viewModel.CheckpointsRequested -= OnCheckpointsRequested;
        _viewModel.ContextMemoryRequested -= OnContextMemoryRequested;
        _viewModel.QuestionFocusRequested -= OnQuestionFocusRequested;
        _viewModel.Dispose();
    }

    private void OnChatScrollRequested(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (!_followChat || _chatScrollPending)
            return;

        // Coalesce requests while allowing the reader to scroll away from the end.
        _chatScrollPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _chatScrollPending = false;
            if (_followChat)
            {
                ScrollChatToEnd();
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (_followChat)
                        ScrollChatToEnd();
                }));
            }
        }));
    }

    private void ScrollChatToEnd()
    {
        if (_chatScrollViewer is not null)
            _chatScrollViewer.ScrollToEnd();
        else if (_viewModel.Messages.Count > 0)
            ChatList.ScrollIntoView(_viewModel.Messages[^1]);
    }

    private void OnChatScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer viewer ||
            viewer.TemplatedParent != ChatList)
            return;

        _chatScrollViewer = viewer;
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0 && e.VerticalChange != 0)
            _followChat = viewer.ScrollableHeight - viewer.VerticalOffset <= 24;
        else if (viewer.ScrollableHeight <= 0)
            _followChat = true;
        else if (_followChat && e.ExtentHeightChange > 0)
            OnChatScrollRequested(this, EventArgs.Empty);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var result = DarkTitleBar.Apply(this);
        if (result != 0)
        {
            _logger.LogDebug("The dark window title bar is not supported by this Windows build (HRESULT {HResult}).", result);
        }

        WindowFrame.ApplyRoundedCorners(this, 8);
    }

    private void MinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeClicked(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
