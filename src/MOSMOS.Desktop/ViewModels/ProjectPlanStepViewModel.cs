namespace MOSMOS.Desktop.ViewModels;

/// <summary>One step of the in-chat todo list maintained by the agent.</summary>
public sealed class ProjectPlanStepViewModel
{
    public ProjectPlanStepViewModel(string glyph, string text)
    {
        Glyph = glyph;
        Text = text;
        IsCompleted = glyph == "✓";
        IsActive = glyph == "▶";
    }

    public string Glyph { get; }

    public string Text { get; }

    public bool IsCompleted { get; }

    public bool IsActive { get; }
}
