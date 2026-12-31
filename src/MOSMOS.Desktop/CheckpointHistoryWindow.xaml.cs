using System.Windows;
using System.Windows.Controls;
using MOSMOS.Models;
using MOSMOS.Tools.Checkpoints;

namespace MOSMOS.Desktop;

public partial class CheckpointHistoryWindow : Window
{
    private readonly IWorkspaceCheckpointService _checkpoints;
    private readonly string _root;
    private bool _closed;
    private bool _busy;
    private int _refreshVersion;
    private string? _pendingSelectionId;

    public CheckpointHistoryWindow(IWorkspaceCheckpointService checkpoints, string root)
    {
        _checkpoints = checkpoints ?? throw new ArgumentNullException(nameof(checkpoints));
        _root = root;
        InitializeComponent();
        Title = $"Workspace checkpoints · {System.IO.Path.GetFileName(root)}";
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        SourceInitialized += (_, _) => WindowFrame.ApplyRoundedCorners(this, 8);
        _checkpoints.CheckpointCreated += OnCheckpointCreated;
        Loaded += async (_, _) => await RefreshAsync();
        Closed += (_, _) =>
        {
            _closed = true;
            _checkpoints.CheckpointCreated -= OnCheckpointCreated;
        };
    }

    private void OnCheckpointCreated(object? sender, WorkspaceCheckpoint checkpoint)
    {
        if (!_closed && string.Equals(checkpoint.WorkspaceRoot, _root, StringComparison.OrdinalIgnoreCase))
        {
            Dispatcher.BeginInvoke(new Action(async () => await RefreshAsync()));
        }
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void CreateClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed)
        {
            return;
        }

        SetBusy(true);
        SetStatus("Creating checkpoint…", success: true);
        try
        {
            var checkpoint = await _checkpoints.CreateCheckpointAsync(_root, "Manual checkpoint", taskId: null);
            if (_closed)
            {
                return;
            }

            SetStatus($"Created checkpoint with {checkpoint.Files.Count} file(s).", success: true);
            await RefreshAsync(checkpoint.Id);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                SetStatus($"Could not create checkpoint: {ex.Message}", success: false);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void RestoreClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed || CheckpointsList.SelectedItem is not WorkspaceCheckpoint checkpoint)
        {
            return;
        }

        var name = string.IsNullOrWhiteSpace(checkpoint.Label)
            ? checkpoint.CreatedAt.ToString("g")
            : checkpoint.Label;
        var confirm = MessageBox.Show(
            this,
            $"Restore checkpoint \"{name}\"?\n\nMOSMOS restores only files it changed after this checkpoint. Files you edited outside MOSMOS or that have unsaved editor changes are left untouched and reported as conflicts.",
            "Restore checkpoint",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        SetBusy(true);
        try
        {
            var result = await _checkpoints.RestoreCheckpointAsync(_root, checkpoint.Id);
            if (_closed)
            {
                return;
            }

            var message = result.Message;
            if (result.Conflicts.Count > 0 && !message.Contains("conflict", StringComparison.OrdinalIgnoreCase))
            {
                message += $" Conflicts: {string.Join(", ", result.Conflicts)}";
            }

            SetStatus(message, result.Success);
            await RefreshAsync(checkpoint.Id);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                SetStatus($"Restore failed: {ex.Message}", success: false);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task RefreshAsync(string? selectId = null)
    {
        if (_closed)
        {
            return;
        }

        var version = ++_refreshVersion;
        var preferredId = selectId
            ?? _pendingSelectionId
            ?? (CheckpointsList.SelectedItem as WorkspaceCheckpoint)?.Id;
        try
        {
            var checkpoints = await _checkpoints.LoadCheckpointsAsync(_root);
            if (_closed || version != _refreshVersion)
            {
                return;
            }

            CheckpointsList.ItemsSource = checkpoints;
            var selected = checkpoints.FirstOrDefault(checkpoint => string.Equals(checkpoint.Id, preferredId, StringComparison.OrdinalIgnoreCase))
                ?? checkpoints.FirstOrDefault();
            CheckpointsList.SelectedItem = selected;
            _pendingSelectionId = null;
            if (selected is null)
            {
                ClearDetail("No checkpoints for this workspace yet. Create one before making changes, or checkpoint snapshots are also taken automatically before agent edits.");
            }
            else
            {
                UpdateDetail(selected);
            }

            RestoreButton.IsEnabled = !_busy && selected is not null;
        }
        catch (Exception ex)
        {
            if (!_closed && version == _refreshVersion)
            {
                ClearDetail("Checkpoints could not be loaded.");
                SetStatus($"Could not load checkpoints: {ex.Message}", success: false);
            }
        }
    }

    private void CheckpointSelected(object sender, SelectionChangedEventArgs e)
    {
        var checkpoint = CheckpointsList.SelectedItem as WorkspaceCheckpoint;
        RestoreButton.IsEnabled = !_busy && checkpoint is not null;
        if (checkpoint is not null)
        {
            UpdateDetail(checkpoint);
        }
    }

    private void UpdateDetail(WorkspaceCheckpoint checkpoint)
    {
        DetailTitle.Text = string.IsNullOrWhiteSpace(checkpoint.Label)
            ? checkpoint.CreatedAt.ToString("g")
            : checkpoint.Label;
        var parts = new List<string>
        {
            checkpoint.Kind == CheckpointKind.Git ? "Git-aware snapshot" : "Local backup snapshot",
            checkpoint.CreatedAt.ToString("g"),
            $"{checkpoint.Files.Count} file(s)",
        };
        if (!string.IsNullOrWhiteSpace(checkpoint.TaskId))
        {
            parts.Add($"task {checkpoint.TaskId}");
        }

        if (!string.IsNullOrWhiteSpace(checkpoint.GitBranch))
        {
            parts.Add($"branch {checkpoint.GitBranch}");
        }

        if (!string.IsNullOrWhiteSpace(checkpoint.GitHead))
        {
            parts.Add($"HEAD {checkpoint.GitHead[..Math.Min(8, checkpoint.GitHead.Length)]}");
        }

        DetailMeta.Text = string.Join(" · ", parts);
        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(checkpoint.Note))
        {
            notes.Add(checkpoint.Note);
        }

        if (checkpoint.Truncated)
        {
            notes.Add($"{checkpoint.SkippedFileCount} large file(s) were listed as skipped and are not part of this snapshot.");
        }
        else if (checkpoint.SkippedPaths.Count > 0)
        {
            notes.Add($"{checkpoint.SkippedPaths.Count} path(s) were listed as skipped.");
        }

        DetailNote.Text = string.Join(" ", notes);
        FilesList.ItemsSource = checkpoint.Files;
    }

    private void ClearDetail(string note)
    {
        DetailTitle.Text = "No checkpoint selected";
        DetailMeta.Text = string.Empty;
        DetailNote.Text = note;
        FilesList.ItemsSource = null;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CreateButton.IsEnabled = !busy && !_closed;
        RefreshButton.IsEnabled = !busy && !_closed;
        CheckpointsList.IsEnabled = !busy && !_closed;
        RestoreButton.IsEnabled = !busy && !_closed && CheckpointsList.SelectedItem is WorkspaceCheckpoint;
    }

    private void SetStatus(string message, bool success)
    {
        Status.Text = message;
        Status.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        Status.SetResourceReference(TextBlock.ForegroundProperty, success ? "SuccessBrush" : "DangerBrush");
    }

    private void MinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeClicked(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
