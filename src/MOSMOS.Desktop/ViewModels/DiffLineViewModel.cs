namespace MOSMOS.Desktop.ViewModels;

/// <summary>One line rendered in the inline code review of a chat file change.</summary>
public sealed class DiffLineViewModel
{
    public DiffLineViewModel(MOSMOS.Tools.UnifiedDiffLineKind kind, string text, string lineNumber, string language)
    {
        Kind = kind;
        Text = text;
        LineNumber = lineNumber;
        Language = language;
    }

    public MOSMOS.Tools.UnifiedDiffLineKind Kind { get; }

    public string Text { get; }

    /// <summary>Gutter number: the new-file line when present, otherwise the old-file line.</summary>
    public string LineNumber { get; }

    public string Language { get; }

    public bool IsAdded => Kind == MOSMOS.Tools.UnifiedDiffLineKind.Added;

    public bool IsRemoved => Kind == MOSMOS.Tools.UnifiedDiffLineKind.Removed;

    public bool IsHunk => Kind == MOSMOS.Tools.UnifiedDiffLineKind.HunkHeader;

    public bool IsNote => Kind == MOSMOS.Tools.UnifiedDiffLineKind.NoNewline;
}
