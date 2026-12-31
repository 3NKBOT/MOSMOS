using MOSMOS.Core.Text;
using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>
/// Expandable code-review row for one file change recorded during an assistant turn. Carries the before/after diff
/// counts, an inline syntax-highlighted unified diff with line numbers, and reflects the latest journal status so the
/// row can offer a safe undo when the change is still applied.
/// </summary>
public sealed class ChangeReviewItemViewModel : ObservableObject
{
    private const int MaximumInlineDiffLines = 400;

    private FileChangeRecord _record;
    private string _notice;
    private bool _isBusy;
    private bool _isExpanded;
    private string _diffText;
    private int _addedLines;
    private int _removedLines;
    private bool _isDiffTruncated;

    public ChangeReviewItemViewModel(FileChangeRecord record, bool expanded = false)
    {
        _record = record ?? throw new ArgumentNullException(nameof(record));
        _notice = record.Status is FileChangeStatus.Conflict or FileChangeStatus.Rejected
            ? record.Error ?? string.Empty
            : string.Empty;
        _isExpanded = expanded || record.Status is FileChangeStatus.Conflict or FileChangeStatus.Rejected;

        var separator = record.RelativePath.LastIndexOfAny(['/', '\\']);
        DirectoryLabel = separator >= 0 ? record.RelativePath[..(separator + 1)] : string.Empty;
        FileNameLabel = separator >= 0 ? record.RelativePath[(separator + 1)..] : record.RelativePath;
        Language = SyntaxHighlighter.LanguageFromPath(record.RelativePath);
        _diffText = string.Empty;
        DiffLines = [];
        RefreshDiff(record);
    }

    public FileChangeRecord Record => _record;

    public string ChangeId => _record.Id;

    public string RelativePath => _record.RelativePath;

    public string DirectoryLabel { get; }

    public string FileNameLabel { get; }

    /// <summary>Canonical language id used by <see cref="SyntaxHighlighter"/> for inline diff highlighting.</summary>
    public string Language { get; }

    public string DiffText => _diffText;

    public IReadOnlyList<DiffLineViewModel> DiffLines { get; private set; }

    public bool HasDiffLines => DiffLines.Count > 0;

    public bool IsDiffTruncated
    {
        get => _isDiffTruncated;
        private set
        {
            if (SetProperty(ref _isDiffTruncated, value))
            {
                OnPropertyChanged(nameof(DiffTruncatedNotice));
            }
        }
    }

    public string DiffTruncatedNotice => IsDiffTruncated
        ? $"Showing the first {MaximumInlineDiffLines} diff lines. Open the change inspector for the full diff."
        : string.Empty;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public int AddedLines
    {
        get => _addedLines;
        private set
        {
            if (SetProperty(ref _addedLines, value))
            {
                NotifyStats();
            }
        }
    }

    public int RemovedLines
    {
        get => _removedLines;
        private set
        {
            if (SetProperty(ref _removedLines, value))
            {
                NotifyStats();
            }
        }
    }

    public string AddedText => $"+{AddedLines}";

    public string RemovedText => $"−{RemovedLines}";

    public string StatsText => $"+{AddedLines} −{RemovedLines}";

    public bool HasAddedLines => AddedLines > 0;

    public bool HasRemovedLines => RemovedLines > 0;

    public bool HasStats => HasAddedLines || HasRemovedLines;

    public string OperationLabel => _record.Operation switch
    {
        FileChangeOperation.Create => "Created",
        FileChangeOperation.Delete => "Deleted",
        FileChangeOperation.EditorSave => "Saved",
        FileChangeOperation.Rollback => "Rollback",
        FileChangeOperation.CheckpointRestore => "Restored",
        _ => "Edited",
    };

    public string StatusLabel => _record.Status switch
    {
        FileChangeStatus.Applied => "applied",
        FileChangeStatus.Verified => "verified",
        FileChangeStatus.RolledBack => "undone",
        FileChangeStatus.Rejected => "rejected",
        FileChangeStatus.Conflict => "conflict",
        _ => "pending",
    };

    /// <summary>Hide the routine applied/verified status so the header stays as clean as a code-review row.</summary>
    public bool ShowStatusLabel => _record.Status is not (FileChangeStatus.Applied or FileChangeStatus.Verified);

    public bool CanUndo => !_isBusy && _record.Status is FileChangeStatus.Applied or FileChangeStatus.Verified;

    public bool IsRolledBack => _record.Status == FileChangeStatus.RolledBack;

    public bool HasConflict => _record.Status == FileChangeStatus.Conflict;

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanUndo));
            }
        }
    }

    /// <summary>Per-row feedback such as a rollback confirmation or the reason undo was refused.</summary>
    public string Notice
    {
        get => _notice;
        private set
        {
            if (SetProperty(ref _notice, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasNotice));
            }
        }
    }

    public bool HasNotice => !string.IsNullOrEmpty(_notice);

    public void SetNotice(string? notice) => Notice = string.IsNullOrWhiteSpace(notice) ? string.Empty : notice.Trim();

    public void Update(FileChangeRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var diffChanged = !string.Equals(_record.UnifiedDiff, record.UnifiedDiff, StringComparison.Ordinal)
            || !string.Equals(_record.OriginalContent, record.OriginalContent, StringComparison.Ordinal)
            || !string.Equals(_record.ModifiedContent, record.ModifiedContent, StringComparison.Ordinal);
        _record = record;
        if (diffChanged)
        {
            RefreshDiff(record);
        }

        if (record.Status is FileChangeStatus.Conflict or FileChangeStatus.Rejected)
        {
            IsExpanded = true;
        }

        OnPropertyChanged(nameof(Record));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(ShowStatusLabel));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(IsRolledBack));
        OnPropertyChanged(nameof(HasConflict));
    }

    private void RefreshDiff(FileChangeRecord record)
    {
        var diff = record.UnifiedDiff ?? UnifiedDiff.Generate(record.OriginalContent, record.ModifiedContent, record.RelativePath);
        _diffText = diff;
        var counts = UnifiedDiff.CountChanges(diff);
        _addedLines = counts.Added;
        _removedLines = counts.Removed;
        NotifyStats();

        var numbered = UnifiedDiff.ParseNumbered(diff);
        var lines = new List<DiffLineViewModel>(Math.Min(numbered.Count, MaximumInlineDiffLines + 1));
        var truncated = false;
        foreach (var line in numbered)
        {
            if (line.Kind == UnifiedDiffLineKind.FileHeader)
            {
                continue;
            }

            if (lines.Count >= MaximumInlineDiffLines)
            {
                truncated = true;
                break;
            }

            var lineNumber = line.NewLine?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? line.OldLine?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? string.Empty;
            var lineLanguage = line.Kind is UnifiedDiffLineKind.HunkHeader or UnifiedDiffLineKind.NoNewline
                ? "plaintext"
                : Language;
            lines.Add(new DiffLineViewModel(line.Kind, line.Text, lineNumber, lineLanguage));
        }

        if (lines.Count == 0)
        {
            lines.Add(new DiffLineViewModel(UnifiedDiffLineKind.Context, "No textual diff available.", string.Empty, "plaintext"));
        }

        DiffLines = lines;
        IsDiffTruncated = truncated;
        OnPropertyChanged(nameof(DiffLines));
        OnPropertyChanged(nameof(HasDiffLines));
        OnPropertyChanged(nameof(DiffText));
    }

    private void NotifyStats()
    {
        OnPropertyChanged(nameof(AddedText));
        OnPropertyChanged(nameof(RemovedText));
        OnPropertyChanged(nameof(StatsText));
        OnPropertyChanged(nameof(HasAddedLines));
        OnPropertyChanged(nameof(HasRemovedLines));
        OnPropertyChanged(nameof(HasStats));
    }
}
