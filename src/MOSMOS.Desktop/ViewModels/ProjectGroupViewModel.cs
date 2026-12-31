using System.Collections.ObjectModel;
using System.IO;
using MOSMOS.Core.Localization;
using MOSMOS.Core.Services;
using MOSMOS.Desktop.Services;

namespace MOSMOS.Desktop.ViewModels;

public sealed class ProjectGroupViewModel : ObservableObject
{
    private bool _isExpanded = true;
    private bool _isActive;
    private bool _isArchived;

    public ProjectGroupViewModel(string? path)
    {
        Path = path;
    }

    public void RefreshLanguage() => OnPropertyChanged(nameof(Name));

    public string? Path { get; }
    private string ComputeName()
    {
        var name = Path is null ? UiTextCatalog.Get(LocalizationService.ActiveLanguage, "Loc.Project.GeneralChats") : new DirectoryInfo(Path).Name;
        return string.IsNullOrWhiteSpace(name) ? Path ?? name : name;
    }

    public string Name => ComputeName();
    public ObservableCollection<ChatHistorySummary> Chats { get; } = [];
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }
    public bool IsActive { get => _isActive; set => SetProperty(ref _isActive, value); }
    public bool IsArchived { get => _isArchived; set => SetProperty(ref _isArchived, value); }
    public bool CanArchive => !string.IsNullOrWhiteSpace(Path);
}
