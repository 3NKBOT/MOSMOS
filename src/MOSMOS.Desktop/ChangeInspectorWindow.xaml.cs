using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using MOSMOS.Core.Text;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Changes;

namespace MOSMOS.Desktop;

public partial class ChangeInspectorWindow : Window
{
    private readonly IWorkspaceChangeManager _changes;
    private readonly string _root;
    private readonly bool _canOpenInEditor;
    private bool _closed;
    private bool _isRollingBack;
    private int _refreshVersion;
    private string? _pendingFocusChangeId;

    public ChangeInspectorWindow(
        IWorkspaceChangeManager changes,
        string root,
        string? focusChangeId = null,
        bool canOpenInEditor = true)
    {
        _changes = changes;
        _root = root;
        _canOpenInEditor = canOpenInEditor;
        _pendingFocusChangeId = focusChangeId;
        InitializeComponent();
        Title = $"Workspace change history · {System.IO.Path.GetFileName(root)}";
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        SourceInitialized += (_, _) => WindowFrame.ApplyRoundedCorners(this, 8);
        _changes.ChangeRecorded += OnChangeRecorded;
        Loaded += async (_, _) => await RefreshAsync();
        Closed += (_, _) =>
        {
            _closed = true;
            _changes.ChangeRecorded -= OnChangeRecorded;
        };
    }

    public event EventHandler<string>? OpenInEditorRequested;

    private void OnChangeRecorded(object? sender, FileChangeRecord change)
    {
        if (!_closed && string.Equals(change.WorkspaceRoot, _root, StringComparison.OrdinalIgnoreCase))
        {
            Dispatcher.BeginInvoke(new Action(async () => await RefreshAsync()));
        }
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OpenInEditorClicked(object sender, RoutedEventArgs e)
    {
        if (ChangesList.SelectedItem is FileChangeRecord record)
        {
            OpenInEditorRequested?.Invoke(this, record.RelativePath);
        }
    }

    /// <summary>Selects the requested change on the next refresh; used when the chat opens the inspector on one diff.</summary>
    public void FocusChange(string? changeId)
    {
        if (string.IsNullOrWhiteSpace(changeId) || _closed)
        {
            return;
        }

        _pendingFocusChangeId = changeId;
        if (IsLoaded)
        {
            _ = RefreshAsync();
        }
    }

    private async Task RefreshAsync()
    {
        if (_closed)
        {
            return;
        }

        var version = ++_refreshVersion;
        var selectedId = (ChangesList.SelectedItem as FileChangeRecord)?.Id;
        try
        {
            var records = await _changes.LoadChangesAsync(_root);
            if (_closed || version != _refreshVersion)
            {
                return;
            }

            var preferredId = _pendingFocusChangeId ?? selectedId;
            ChangesList.ItemsSource = records;
            ChangesList.SelectedItem = records.FirstOrDefault(record => string.Equals(record.Id, preferredId, StringComparison.OrdinalIgnoreCase))
                ?? records.FirstOrDefault();
            _pendingFocusChangeId = null;
            if (records.Count == 0)
            {
                ClearPreview();
                Summary.Text = "No recorded changes for this workspace.";
                UndoButton.IsEnabled = false;
                OpenInEditorButton.IsEnabled = false;
            }
        }
        catch (Exception ex)
        {
            if (!_closed && version == _refreshVersion)
            {
                Summary.Text = $"Could not load change history: {ex.Message}";
            }
        }
    }

    private async void UndoClicked(object sender, RoutedEventArgs e)
    {
        if (_isRollingBack || ChangesList.SelectedItem is not FileChangeRecord record)
        {
            return;
        }

        if (record.Status is not (FileChangeStatus.Applied or FileChangeStatus.Verified))
        {
            SetRollbackStatus($"Only applied changes can be undone. This change is {record.Status}.", success: false);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"Undo \"{record.RelativePath}\"?\n\nMOSMOS restores the content from before this change. Undo is refused if the file was edited outside MOSMOS or has unsaved editor changes.",
            "Undo change",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _isRollingBack = true;
        UndoButton.IsEnabled = false;
        try
        {
            var result = await _changes.RollbackChangeAsync(_root, record.Id);
            SetRollbackStatus(result.Message, result.Success);
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MOSMOS.Tools.WorkspaceAccessException)
        {
            SetRollbackStatus($"Undo failed: {ex.Message}", success: false);
        }
        finally
        {
            _isRollingBack = false;
            UndoButton.IsEnabled = ChangesList.SelectedItem is FileChangeRecord selected
                && selected.Status is FileChangeStatus.Applied or FileChangeStatus.Verified;
        }
    }

    private void SetRollbackStatus(string message, bool success)
    {
        RollbackStatus.Text = message;
        RollbackStatus.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        RollbackStatus.SetResourceReference(TextBlock.ForegroundProperty, success ? "SuccessBrush" : "DangerBrush");
    }

    private void ChangeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ChangesList.SelectedItem is not FileChangeRecord record)
        {
            UndoButton.IsEnabled = false;
            OpenInEditorButton.IsEnabled = false;
            return;
        }

        UndoButton.IsEnabled = !_isRollingBack && record.Status is FileChangeStatus.Applied or FileChangeStatus.Verified;
        OpenInEditorButton.IsEnabled = _canOpenInEditor && !_isRollingBack;
        BeforeLabel.Text = record.OriginalContent is null ? "BEFORE · FILE ABSENT" : "BEFORE";
        AfterLabel.Text = record.ModifiedContent is null ? "AFTER · FILE ABSENT" : "AFTER";
        var language = SyntaxHighlighter.LanguageFromPath(record.RelativePath);
        BeforePreview.Document = Highlight(record.OriginalContent ?? string.Empty, language);
        AfterPreview.Document = Highlight(record.ModifiedContent ?? string.Empty, language);

        var diff = record.UnifiedDiff ?? UnifiedDiff.Generate(
            record.OriginalContent, record.ModifiedContent, record.RelativePath);
        var counts = UnifiedDiff.CountChanges(diff);
        var lines = UnifiedDiff.Parse(diff);
        var paragraph = new Paragraph { Margin = new Thickness(0), LineHeight = 22 };
        const int maxDisplayLines = 5000;
        foreach (var line in lines.Take(maxDisplayLines))
        {
            var run = new Run(line.Text)
            {
                Foreground = line.Kind switch
                {
                    UnifiedDiffLineKind.Added => CodeTheme.DiffAdded,
                    UnifiedDiffLineKind.Removed => CodeTheme.DiffRemoved,
                    UnifiedDiffLineKind.HunkHeader => CodeTheme.DiffHeader,
                    UnifiedDiffLineKind.FileHeader => CodeTheme.Header,
                    _ => CodeTheme.Plain,
                },
            };
            if (line.Kind == UnifiedDiffLineKind.Added)
            {
                run.FontWeight = FontWeights.SemiBold;
            }
            else if (line.Kind is UnifiedDiffLineKind.Removed or UnifiedDiffLineKind.HunkHeader)
            {
                run.FontStyle = FontStyles.Italic;
            }

            paragraph.Inlines.Add(run);
            paragraph.Inlines.Add(new LineBreak());
        }

        DiffPreview.Document = new FlowDocument(paragraph) { PagePadding = new Thickness(0) };
        Summary.Text = $"{record.RelativePath} · {record.Status} · +{counts.Added} / −{counts.Removed}"
            + (lines.Count > maxDisplayLines ? $" · Showing first {maxDisplayLines} diff lines" : string.Empty);
    }

    private void ClearPreview()
    {
        BeforePreview.Document = new FlowDocument();
        AfterPreview.Document = new FlowDocument();
        DiffPreview.Document = new FlowDocument();
    }

    private static FlowDocument Highlight(string source, string language)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0), LineHeight = 22 };
        foreach (var token in SyntaxHighlighter.Tokenize(source, language))
        {
            var parts = token.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (var index = 0; index < parts.Length; index++)
            {
                if (index > 0)
                {
                    paragraph.Inlines.Add(new LineBreak());
                }

                if (parts[index].Length == 0)
                {
                    continue;
                }

                var run = new Run(parts[index]);
                CodeTheme.StyleRun(run, token.Kind);
                paragraph.Inlines.Add(run);
            }
        }

        return new FlowDocument(paragraph) { PagePadding = new Thickness(0) };
    }

    private void MinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeClicked(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
