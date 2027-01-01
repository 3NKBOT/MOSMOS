using System.Collections.ObjectModel;
using MOSMOS.Core.Localization;
using MOSMOS.Desktop.Services;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>In-chat todo list rendered inside the assistant turn and updated as the checklist changes.</summary>
public sealed class TodoListTraceViewModel : ChatTraceItem
{
    private string _goal = string.Empty;
    private string _state = string.Empty;
    private string _raw = string.Empty;
    private bool _isExpanded = true;

    public ObservableCollection<ProjectPlanStepViewModel> Steps { get; } = [];

    /// <summary>Whether the checklist body is visible in the chat card.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public string Goal
    {
        get => _goal;
        private set => SetProperty(ref _goal, value);
    }

    public string State
    {
        get => _state;
        private set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(StateLabel));
            }
        }
    }

    public string Raw
    {
        get => _raw;
        private set => SetProperty(ref _raw, value);
    }

    public string StateLabel => State switch
    {
        "completed" => UiTextCatalog.Get(LocalizationService.ActiveLanguage, "Loc.Todo.Completed"),
        "review_needed" => UiTextCatalog.Get(LocalizationService.ActiveLanguage, "Loc.Todo.ReviewNeeded"),
        "interrupted" => UiTextCatalog.Get(LocalizationService.ActiveLanguage, "Loc.Todo.Interrupted"),
        "in_progress" => UiTextCatalog.Get(LocalizationService.ActiveLanguage, "Loc.Todo.InProgress"),
        "" => UiTextCatalog.Get(LocalizationService.ActiveLanguage, "Loc.Todo.Default"),
        _ => State.Replace('_', ' '),
    };

    public void RefreshLanguage() => OnPropertyChanged(nameof(StateLabel));

    public int TotalCount => Steps.Count;

    public int CompletedCount => Steps.Count(step => step.IsCompleted);

    /// <summary>Completion ratio in the 0..1 range used by the card progress bar.</summary>
    public double ProgressFraction => TotalCount == 0 ? 0 : (double)CompletedCount / TotalCount;

    public string ProgressLabel
    {
        get
        {
            if (Steps.Count == 0)
            {
                return string.Empty;
            }

            return $"{CompletedCount}/{TotalCount}";
        }
    }

    public void Update(string goal, string state, IReadOnlyList<ProjectPlanStepViewModel> steps, string raw)
    {
        Goal = goal;
        State = state;
        Raw = raw;
        Steps.Clear();
        foreach (var step in steps)
        {
            Steps.Add(step);
        }

        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(CompletedCount));
        OnPropertyChanged(nameof(ProgressFraction));
        OnPropertyChanged(nameof(ProgressLabel));
    }
}
