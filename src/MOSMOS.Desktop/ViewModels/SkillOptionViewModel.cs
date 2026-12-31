using MOSMOS.Models;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>Selectable entry in the Skills picker.</summary>
public sealed class SkillOptionViewModel : ObservableObject
{
    private readonly Action<SkillOptionViewModel>? _selectionChanged;
    private bool _isSelected;

    public SkillOptionViewModel(Skill skill, bool isSelected, Action<SkillOptionViewModel>? selectionChanged = null)
    {
        Skill = skill ?? throw new ArgumentNullException(nameof(skill));
        _isSelected = isSelected;
        _selectionChanged = selectionChanged;
    }

    public Skill Skill { get; }

    public string Name => Skill.Name;

    public string Description => string.IsNullOrWhiteSpace(Skill.Description) ? "No description provided." : Skill.Description;

    public string SourceLabel => string.IsNullOrWhiteSpace(Skill.SourcePath) ? "SKILL.md" : Skill.SourcePath!;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _selectionChanged?.Invoke(this);
            }
        }
    }
}
