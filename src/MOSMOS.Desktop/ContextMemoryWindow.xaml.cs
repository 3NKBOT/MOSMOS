using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using MOSMOS.Context;
using MOSMOS.Core.Abstractions;
using MOSMOS.Memory;

namespace MOSMOS.Desktop;

public sealed class ContextMemoryNoteItem
{
    public ContextMemoryNoteItem(ProjectMemoryEntry entry)
    {
        Entry = entry;
        var collapsed = string.Join(' ', entry.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Preview = collapsed.Length <= 140 ? collapsed : collapsed[..139] + "…";
    }

    public ProjectMemoryEntry Entry { get; }
    public string Key => Entry.Key;
    public string Preview { get; }
    public string UpdatedLabel => Entry.UpdatedAtUtc.ToLocalTime().ToString("g");
    public bool Pinned => Entry.Pinned;
    public bool Ignored => Entry.Ignored;
}

public sealed class ContextMemoryPlanItem
{
    public ContextMemoryPlanItem(SavedProjectPlan saved, string currentSessionId)
    {
        Saved = saved;
        Goal = string.IsNullOrWhiteSpace(saved.Plan.Goal) ? "(no goal)" : saved.Plan.Goal;
        IsCurrent = currentSessionId.Length > 0
            && string.Equals(saved.SessionId, currentSessionId, StringComparison.OrdinalIgnoreCase);
    }

    public SavedProjectPlan Saved { get; }
    public string SessionId => Saved.SessionId;
    public string Goal { get; }
    public string StateLabel => Saved.Plan.State;
    public string Meta => $"{Saved.Plan.Steps.Count} step(s) · updated {Saved.UpdatedAtUtc.ToLocalTime():g}";
    public bool IsCurrent { get; }
}

public partial class ContextMemoryWindow : Window
{
    private readonly ProjectContextService _project;
    private readonly ISettingsService _settings;
    private readonly string _root;
    private readonly string _sessionId;
    private readonly ILogger<ContextMemoryWindow> _logger;
    private bool _closed;
    private bool _busy;
    private bool _loaded;
    private bool _previewing;
    private string? _editingKey;
    private bool _suppressNoteSelection;
    private bool _suppressPlanSelection;

    public event EventHandler? PlansChanged;

    public ContextMemoryWindow(
        ProjectContextService project,
        ISettingsService settings,
        string root,
        string sessionId,
        string? previewGoal,
        ILogger<ContextMemoryWindow> logger)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _sessionId = sessionId ?? string.Empty;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        InitializeComponent();
        Title = $"Context & memory · {Path.GetFileName(root)}";
        WorkspaceSubtitle.Text = root;
        WorkspaceSubtitle.ToolTip = root;
        GoalBox.Text = previewGoal ?? string.Empty;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        SourceInitialized += (_, _) => WindowFrame.ApplyRoundedCorners(this, 8);
        Loaded += OnLoaded;
        Closed += (_, _) => _closed = true;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        _loaded = true;
        try
        {
            await RefreshNotesAsync(null);
            await RefreshPlansAsync(null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Loading project memory failed.");
            if (!_closed)
            {
                SetFooter($"Could not load project memory: {ex.Message}", error: true);
            }
        }
        finally
        {
            UpdateButtons();
        }

        if (!_closed && Tabs.SelectedIndex == 2)
        {
            await LoadPreviewAsync();
        }
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed)
        {
            return;
        }

        var selectedNoteKey = (NotesList.SelectedItem as ContextMemoryNoteItem)?.Key;
        var keepNewNoteDraft = selectedNoteKey is null && _editingKey is null;
        var selectedPlanSession = (PlansList.SelectedItem as ContextMemoryPlanItem)?.SessionId;
        SetBusy(true);
        try
        {
            await RefreshNotesAsync(selectedNoteKey, keepNewNoteDraft);
            await RefreshPlansAsync(selectedPlanSession);
            SetFooter("Project memory and task plans refreshed.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Refreshing project memory failed.");
            if (!_closed)
            {
                SetFooter($"Could not refresh project memory: {ex.Message}", error: true);
            }
        }
        finally
        {
            SetBusy(false);
        }

        if (!_closed && Tabs.SelectedIndex == 2)
        {
            await LoadPreviewAsync();
        }
    }

    private async void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _closed || _busy || !ReferenceEquals(e.Source, Tabs))
        {
            return;
        }

        if (Tabs.SelectedIndex == 2)
        {
            await LoadPreviewAsync();
        }
    }

    private async Task RefreshNotesAsync(string? selectKey, bool preferNewNote = false)
    {
        var previousKey = selectKey ?? (NotesList.SelectedItem as ContextMemoryNoteItem)?.Key ?? _editingKey;
        var notes = await _project.ListNotesAsync(_root, CancellationToken.None);
        if (_closed)
        {
            return;
        }

        var items = notes.Select(entry => new ContextMemoryNoteItem(entry)).ToList();
        var target = previousKey is null
            ? null
            : items.FirstOrDefault(item => string.Equals(item.Key, previousKey, StringComparison.OrdinalIgnoreCase));
        target ??= preferNewNote ? null : items.FirstOrDefault();

        _suppressNoteSelection = true;
        try
        {
            NotesList.ItemsSource = items;
            NotesList.SelectedItem = target;
        }
        finally
        {
            _suppressNoteSelection = false;
        }

        NotesEmptyLabel.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (preferNewNote)
        {
            BeginNewNote(clearFields: false);
        }
        else
        {
            ShowNoteSelection(target);
        }
    }

    private void NoteSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNoteSelection || _closed)
        {
            return;
        }

        ShowNoteSelection(NotesList.SelectedItem as ContextMemoryNoteItem);
    }

    private void ShowNoteSelection(ContextMemoryNoteItem? item)
    {
        if (item is null)
        {
            BeginNewNote(clearFields: true);
            return;
        }

        _editingKey = item.Key;
        NoteEditorTitle.Text = "Edit note";
        NoteKeyBox.Text = item.Key;
        NoteKeyBox.IsReadOnly = true;
        NoteContentBox.Text = item.Entry.Content;
        PinCheck.IsChecked = item.Pinned;
        IgnoreCheck.IsChecked = item.Ignored;
        ClearStatus(MemoryStatus);
        UpdateButtons();
    }

    private void BeginNewNote(bool clearFields)
    {
        _suppressNoteSelection = true;
        try
        {
            NotesList.SelectedItem = null;
        }
        finally
        {
            _suppressNoteSelection = false;
        }

        _editingKey = null;
        NoteEditorTitle.Text = "New note";
        NoteKeyBox.IsReadOnly = false;
        if (clearFields)
        {
            NoteKeyBox.Text = string.Empty;
            NoteContentBox.Text = string.Empty;
            PinCheck.IsChecked = false;
            IgnoreCheck.IsChecked = false;
        }

        ClearStatus(MemoryStatus);
        UpdateButtons();
    }

    private void NewNoteClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed)
        {
            return;
        }

        BeginNewNote(clearFields: true);
        NoteKeyBox.Focus();
    }

    private async void SaveNoteClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed)
        {
            return;
        }

        var key = NoteKeyBox.Text.Trim();
        var content = NoteContentBox.Text.Trim();
        if (key.Length == 0)
        {
            SetStatus(MemoryStatus, "Enter a note key before saving.", success: false);
            NoteKeyBox.Focus();
            return;
        }

        if (content.Length == 0)
        {
            SetStatus(MemoryStatus, "Enter note content before saving.", success: false);
            NoteContentBox.Focus();
            return;
        }

        var creating = _editingKey is null;
        var pinned = PinCheck.IsChecked == true;
        var ignored = IgnoreCheck.IsChecked == true;
        SetBusy(true);
        try
        {
            await _project.SaveNoteAsync(_root, key, content, pinned, ignored, CancellationToken.None);
            if (_closed)
            {
                return;
            }

            await RefreshNotesAsync(key);
            if (_closed)
            {
                return;
            }

            var state = ignored ? " It is ignored in injected context." : pinned ? " It is pinned." : string.Empty;
            var message = creating ? $"Saved note \"{key}\".{state}" : $"Updated note \"{key}\".{state}";
            SetStatus(MemoryStatus, message, success: true);
            SetFooter($"Saved note \"{key}\". Changes apply to the next agent task.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Saving project note failed.");
            if (!_closed)
            {
                SetStatus(MemoryStatus, $"Could not save note: {ex.Message}", success: false);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void DeleteNoteClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed || _editingKey is not { } key || NotesList.SelectedItem is not ContextMemoryNoteItem selected)
        {
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"Delete project note \"{key}\"?\n\n{selected.Preview}\n\nThis cannot be undone. Future agent tasks will no longer see this note.",
            "Delete note",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes || _closed)
        {
            return;
        }

        SetBusy(true);
        try
        {
            var removed = await _project.ForgetNoteAsync(_root, key, CancellationToken.None);
            if (_closed)
            {
                return;
            }

            _editingKey = null;
            await RefreshNotesAsync(null);
            if (_closed)
            {
                return;
            }

            SetStatus(MemoryStatus, removed ? $"Deleted note \"{key}\"." : $"Note \"{key}\" was already gone.", success: true);
            SetFooter($"Deleted note \"{key}\". Changes apply to the next agent task.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Deleting project note failed.");
            if (!_closed)
            {
                SetStatus(MemoryStatus, $"Could not delete note: {ex.Message}", success: false);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task RefreshPlansAsync(string? selectSession)
    {
        var previousSession = selectSession
            ?? (PlansList.SelectedItem as ContextMemoryPlanItem)?.SessionId;
        var plans = await _project.ListPlansAsync(_root, CancellationToken.None);
        if (_closed)
        {
            return;
        }

        var items = plans.Select(plan => new ContextMemoryPlanItem(plan, _sessionId)).ToList();
        var target = previousSession is null
            ? null
            : items.FirstOrDefault(item => string.Equals(item.SessionId, previousSession, StringComparison.OrdinalIgnoreCase));
        target ??= items.FirstOrDefault();

        _suppressPlanSelection = true;
        try
        {
            PlansList.ItemsSource = items;
            PlansList.SelectedItem = target;
        }
        finally
        {
            _suppressPlanSelection = false;
        }

        PlansEmptyLabel.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowPlanSelection(target);
    }

    private void PlanSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPlanSelection || _closed)
        {
            return;
        }

        ShowPlanSelection(PlansList.SelectedItem as ContextMemoryPlanItem);
    }

    private void ShowPlanSelection(ContextMemoryPlanItem? item)
    {
        if (item is null)
        {
            PlanEditorTitle.Text = "No plan selected";
            PlanMeta.Text = string.Empty;
            PlanDetailBox.Text = string.Empty;
            ClearStatus(PlanStatus);
            UpdateButtons();
            return;
        }

        PlanEditorTitle.Text = item.Goal;
        var meta = $"{item.Meta} · session {item.SessionId}";
        PlanMeta.Text = item.IsCurrent ? meta + " · current conversation" : meta;
        PlanDetailBox.Text = ProjectContextService.Format(item.Saved.Plan);
        ClearStatus(PlanStatus);
        UpdateButtons();
    }

    private async void ForgetPlanClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed || PlansList.SelectedItem is not ContextMemoryPlanItem plan)
        {
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"Forget the task plan \"{plan.Goal}\"?\n\nThe workspace memory notes stay saved. The next message in that conversation starts a new plan instead of resuming this one.",
            "Forget task plan",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes || _closed)
        {
            return;
        }

        SetBusy(true);
        try
        {
            var removed = await _project.ForgetPlanAsync(_root, plan.SessionId, CancellationToken.None);
            if (_closed)
            {
                return;
            }

            await RefreshPlansAsync(null);
            if (_closed)
            {
                return;
            }

            SetStatus(PlanStatus, removed ? "Plan forgotten." : "The plan was already gone.", success: true);
            SetFooter(removed ? "Task plan forgotten. The next message in that conversation starts a new plan." : "The task plan was already gone.");
            PlansChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Forgetting the task plan failed.");
            if (!_closed)
            {
                SetStatus(PlanStatus, $"Could not forget plan: {ex.Message}", success: false);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void PreviewClicked(object sender, RoutedEventArgs e) => await LoadPreviewAsync();

    private async void GoalBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await LoadPreviewAsync();
    }

    private async Task LoadPreviewAsync()
    {
        if (_closed || _previewing)
        {
            return;
        }

        _previewing = true;
        PreviewButton.IsEnabled = false;
        var goal = GoalBox.Text.Trim();
        var options = ProjectContextOptions.FromSettings(_settings.Current);
        try
        {
            var reference = await _project.BuildReferenceResultAsync(_root, goal, CancellationToken.None, options);
            if (_closed)
            {
                return;
            }

            BudgetBadgeText.Text = $"BUDGET {reference.CharacterBudget:N0} CHARS";
            UsageBadgeText.Text = $"USED {reference.CharactersUsed:N0} · ~{reference.ApproximateTokens:N0} TOKENS";
            NotesBadgeText.Text = $"NOTES {reference.NotesIncluded} INCLUDED · {reference.PinnedNotesIncluded} PINNED · {reference.NotesOmitted} OMITTED";
            RefsBadgeText.Text = $"CODE REFS {reference.CodeReferencesIncluded} INCLUDED · {reference.CodeReferencesOmitted} OMITTED";
            IgnoredBadgeText.Text = $"IGNORED {reference.IgnoredNotes}";
            MapBadgeText.Text = reference.RepositoryMapIncluded ? "REPO MAP INCLUDED" : "NO REPO MAP";
            ReferenceBox.Text = reference.Text;
            ReferenceEmptyLabel.Visibility = string.IsNullOrWhiteSpace(reference.Text) ? Visibility.Visible : Visibility.Collapsed;
            var goalLabel = goal.Length == 0 ? "no goal" : goal.Length <= 60 ? goal : goal[..60] + "…";
            SetFooter($"Preview for \"{goalLabel}\" · {reference.CharactersUsed:N0} of {reference.CharacterBudget:N0} characters used · {reference.RemainingCharacters:N0} remaining. Changes apply to the next agent task.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Building the project context preview failed.");
            if (!_closed)
            {
                ReferenceBox.Text = string.Empty;
                ReferenceEmptyLabel.Visibility = Visibility.Visible;
                SetFooter($"Could not build the injected context preview: {ex.Message}", error: true);
            }
        }
        finally
        {
            _previewing = false;
            if (!_closed)
            {
                UpdateButtons();
            }
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var idle = !_busy && !_closed;
        RefreshButton.IsEnabled = idle;
        NewNoteButton.IsEnabled = idle;
        PreviewButton.IsEnabled = idle && !_previewing;
        SaveNoteButton.IsEnabled = idle;
        NotesList.IsEnabled = idle;
        PlansList.IsEnabled = idle;
        DeleteNoteButton.IsEnabled = idle && _editingKey is not null && NotesList.SelectedItem is ContextMemoryNoteItem;
        ForgetPlanButton.IsEnabled = idle && PlansList.SelectedItem is ContextMemoryPlanItem;
    }

    private void SetFooter(string message, bool error = false)
    {
        FooterStatus.Text = message;
        FooterStatus.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        FooterStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerBrush" : "TextSecondaryBrush");
    }

    private static void SetStatus(TextBlock target, string message, bool success)
    {
        target.Text = message;
        target.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        target.SetResourceReference(TextBlock.ForegroundProperty, success ? "SuccessBrush" : "DangerBrush");
    }

    private static void ClearStatus(TextBlock target)
    {
        target.Text = string.Empty;
        target.Visibility = Visibility.Collapsed;
    }

    private void MinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeClicked(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
