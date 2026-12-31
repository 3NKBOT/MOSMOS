using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using MOSMOS.Context;
using MOSMOS.Tools;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>Request to open the source editor, optionally on a workspace-relative file and 1-based line.</summary>
public sealed record WorkspaceOpenRequest(string? RelativePath = null, int? Line = null);

public sealed class WorkspaceSearchResultViewModel
{
    public WorkspaceSearchResultViewModel(WorkspaceSearchMatch match)
    {
        RelativePath = match.RelativePath;
        Line = match.Line;
        Column = match.Column;
        Text = match.Text;
    }

    public string RelativePath { get; }
    public int Line { get; }
    public int Column { get; }
    public string Text { get; }
    public string LocationLabel => $"{RelativePath}:{Line}";
}

public sealed class WorkspaceProblemViewModel
{
    public WorkspaceProblemViewModel(CodeDiagnostic diagnostic, string relativePath)
    {
        RelativePath = relativePath;
        Line = diagnostic.Line;
        Column = diagnostic.Column;
        Id = diagnostic.Id;
        Severity = diagnostic.Severity;
        Message = diagnostic.Message;
    }

    public string RelativePath { get; }
    public int Line { get; }
    public int Column { get; }
    public string Id { get; }
    public string Severity { get; }
    public string Message { get; }
    public bool IsError => string.Equals(Severity, "Error", StringComparison.OrdinalIgnoreCase);
    public string SeverityLabel => IsError ? "ERROR" : "WARNING";
    public string LocationLabel => $"{RelativePath}:{Line}:{Column}";
}

public sealed class WorkspaceTreeNodeViewModel : ObservableObject
{
    private readonly Func<WorkspaceTreeNodeViewModel, Task>? _loadChildren;
    private bool _isExpanded;

    public WorkspaceTreeNodeViewModel(
        string name,
        string relativePath,
        bool isDirectory,
        long sizeBytes,
        Func<WorkspaceTreeNodeViewModel, Task>? loadChildren = null,
        bool isPlaceholder = false)
    {
        Name = name;
        RelativePath = relativePath;
        IsDirectory = isDirectory;
        IsPlaceholder = isPlaceholder;
        SizeLabel = isDirectory ? string.Empty : FormatSize(sizeBytes);
        _loadChildren = loadChildren;
    }

    public string Name { get; }
    public string RelativePath { get; }
    public bool IsDirectory { get; }
    public bool IsPlaceholder { get; }
    public string SizeLabel { get; }
    public ObservableCollection<WorkspaceTreeNodeViewModel> Children { get; } = [];
    public bool IsLoadingChildren { get; internal set; }
    internal bool HasLoadedChildren { get; set; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value) && value && IsDirectory && !IsPlaceholder
                && !HasLoadedChildren && _loadChildren is not null)
            {
                _ = LoadAsync();
            }
        }
    }

    internal void AddPlaceholder()
    {
        if (Children.Count == 0)
        {
            Children.Add(new WorkspaceTreeNodeViewModel(string.Empty, string.Empty, isDirectory: false, sizeBytes: 0, isPlaceholder: true));
        }
    }

    internal void ClearChildren() => Children.Clear();

    private async Task LoadAsync()
    {
        try
        {
            await _loadChildren!(this);
        }
        catch
        {
            // The panel's loader reports failures through its status line; keep the expansion event unobserved-safe.
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB",
    };
}

public sealed class WorkspacePanelViewModel : ObservableObject
{
    private readonly WorkspaceExplorerService _explorer;
    private readonly IWorkspaceCodeIndex _codeIndex;
    private readonly ICSharpCodeIntelligence _intelligence;
    private readonly ILogger<WorkspacePanelViewModel> _logger;
    private readonly AsyncRelayCommand _refreshFilesCommand;
    private readonly AsyncRelayCommand _searchCommand;
    private readonly AsyncRelayCommand _refreshProblemsCommand;
    private readonly RelayCommand _openNodeCommand;
    private readonly RelayCommand _attachNodeCommand;
    private readonly RelayCommand _openSearchMatchCommand;
    private readonly RelayCommand _attachSearchMatchCommand;
    private readonly RelayCommand _openProblemCommand;
    private readonly RelayCommand _openEditorCommand;

    private string? _workspaceRoot;
    private int _selectedTabIndex;
    private string _filesStatus = "Expand folders to browse the workspace.";
    private string _searchQuery = string.Empty;
    private string _searchFilePattern = string.Empty;
    private bool _searchCaseSensitive;
    private bool _searchUseRegex;
    private string _searchStatus = string.Empty;
    private string _problemsStatus = "Open Problems or press Refresh to analyze the C# workspace.";
    private bool _isLoadingFiles;
    private bool _isSearching;
    private bool _isLoadingProblems;
    private bool _hasLoadedFiles;
    private bool _hasLoadedProblems;

    public WorkspacePanelViewModel(
        WorkspaceExplorerService explorer,
        IWorkspaceCodeIndex codeIndex,
        ICSharpCodeIntelligence intelligence,
        ILogger<WorkspacePanelViewModel> logger)
    {
        _explorer = explorer ?? throw new ArgumentNullException(nameof(explorer));
        _codeIndex = codeIndex ?? throw new ArgumentNullException(nameof(codeIndex));
        _intelligence = intelligence ?? throw new ArgumentNullException(nameof(intelligence));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _refreshFilesCommand = new AsyncRelayCommand(() => LoadFilesAsync(forceRefresh: true), () => HasWorkspace && !IsLoadingFiles, HandleError);
        _searchCommand = new AsyncRelayCommand(RunSearchAsync, () => HasWorkspace && !IsSearching && !string.IsNullOrWhiteSpace(SearchQuery), HandleError);
        _refreshProblemsCommand = new AsyncRelayCommand(() => RefreshProblemsAsync(forceRefresh: true), () => HasWorkspace && !IsLoadingProblems, HandleError);
        _openNodeCommand = new RelayCommand(
            parameter => { if (parameter is WorkspaceTreeNodeViewModel node) OpenNode(node); },
            parameter => HasWorkspace && parameter is WorkspaceTreeNodeViewModel);
        _attachNodeCommand = new RelayCommand(
            parameter => { if (parameter is WorkspaceTreeNodeViewModel { IsDirectory: false, IsPlaceholder: false } node) AttachFile(node.RelativePath); },
            parameter => HasWorkspace && parameter is WorkspaceTreeNodeViewModel { IsDirectory: false, IsPlaceholder: false });
        _openSearchMatchCommand = new RelayCommand(
            parameter => { if (parameter is WorkspaceSearchResultViewModel match) OpenFile(match.RelativePath, match.Line); },
            parameter => HasWorkspace && parameter is WorkspaceSearchResultViewModel);
        _attachSearchMatchCommand = new RelayCommand(
            parameter => { if (parameter is WorkspaceSearchResultViewModel match) AttachFile(match.RelativePath); },
            parameter => HasWorkspace && parameter is WorkspaceSearchResultViewModel);
        _openProblemCommand = new RelayCommand(
            parameter => { if (parameter is WorkspaceProblemViewModel problem) OpenFile(problem.RelativePath, problem.Line); },
            parameter => HasWorkspace && parameter is WorkspaceProblemViewModel);
        _openEditorCommand = new RelayCommand(() => OpenFileRequested?.Invoke(this, new WorkspaceOpenRequest()), () => HasWorkspace);
    }

    public event EventHandler<WorkspaceOpenRequest>? OpenFileRequested;
    public event EventHandler<string>? AttachFileRequested;

    public ObservableCollection<WorkspaceTreeNodeViewModel> FileNodes { get; } = [];
    public ObservableCollection<WorkspaceSearchResultViewModel> SearchResults { get; } = [];
    public ObservableCollection<WorkspaceProblemViewModel> Problems { get; } = [];

    public bool HasWorkspace => !string.IsNullOrWhiteSpace(_workspaceRoot);
    public string WorkspaceTitle => _workspaceRoot is null
        ? "No project open"
        : new DirectoryInfo(_workspaceRoot).Name is { Length: > 0 } name ? name : _workspaceRoot;
    public string WorkspacePathDisplay => _workspaceRoot ?? string.Empty;
    public string FooterHint => "Double-click a file to open it. + attaches a workspace file or image to the next message.";

    public ICommand RefreshFilesCommand => _refreshFilesCommand;
    public ICommand SearchCommand => _searchCommand;
    public ICommand RefreshProblemsCommand => _refreshProblemsCommand;
    public ICommand OpenNodeCommand => _openNodeCommand;
    public ICommand AttachNodeCommand => _attachNodeCommand;
    public ICommand OpenSearchMatchCommand => _openSearchMatchCommand;
    public ICommand AttachSearchMatchCommand => _attachSearchMatchCommand;
    public ICommand OpenProblemCommand => _openProblemCommand;
    public ICommand OpenEditorCommand => _openEditorCommand;

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, Math.Clamp(value, 0, 2));
    }

    public string FilesStatus
    {
        get => _filesStatus;
        private set => SetProperty(ref _filesStatus, value ?? string.Empty);
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value ?? string.Empty))
            {
                _searchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SearchFilePattern
    {
        get => _searchFilePattern;
        set => SetProperty(ref _searchFilePattern, value ?? string.Empty);
    }

    public bool SearchCaseSensitive
    {
        get => _searchCaseSensitive;
        set => SetProperty(ref _searchCaseSensitive, value);
    }

    public bool SearchUseRegex
    {
        get => _searchUseRegex;
        set => SetProperty(ref _searchUseRegex, value);
    }

    public string SearchStatus
    {
        get => _searchStatus;
        private set => SetProperty(ref _searchStatus, value ?? string.Empty);
    }

    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (SetProperty(ref _isSearching, value))
            {
                _searchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ProblemsStatus
    {
        get => _problemsStatus;
        private set => SetProperty(ref _problemsStatus, value ?? string.Empty);
    }

    public bool IsLoadingFiles
    {
        get => _isLoadingFiles;
        private set
        {
            if (SetProperty(ref _isLoadingFiles, value))
            {
                _refreshFilesCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsLoadingProblems
    {
        get => _isLoadingProblems;
        private set
        {
            if (SetProperty(ref _isLoadingProblems, value))
            {
                _refreshProblemsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public void SetWorkspace(string? workspaceRoot)
    {
        if (string.Equals(_workspaceRoot, workspaceRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _workspaceRoot = workspaceRoot;
        FileNodes.Clear();
        SearchResults.Clear();
        Problems.Clear();
        OnPropertyChanged(nameof(HasSearchResults));
        _hasLoadedFiles = false;
        _hasLoadedProblems = false;
        IsSearching = false;
        FilesStatus = "Expand folders to browse the workspace.";
        SearchStatus = string.Empty;
        ProblemsStatus = "Open Problems or press Refresh to analyze the C# workspace.";
        OnPropertyChanged(nameof(HasWorkspace));
        OnPropertyChanged(nameof(WorkspaceTitle));
        OnPropertyChanged(nameof(WorkspacePathDisplay));
        RaiseCommandStates();
    }

    public async Task EnsureActiveTabLoadedAsync(bool forceRefresh = false)
    {
        if (!HasWorkspace)
        {
            return;
        }

        switch (SelectedTabIndex)
        {
            case 0:
                await LoadFilesAsync(forceRefresh);
                break;
            case 2:
                await RefreshProblemsAsync(forceRefresh);
                break;
        }
    }

    public async Task RunSearchAsync()
    {
        var root = _workspaceRoot;
        if (root is null || IsSearching)
        {
            return;
        }

        var query = SearchQuery.Trim();
        if (query.Length == 0)
        {
            SearchStatus = "Enter text to search for.";
            return;
        }

        IsSearching = true;
        SearchStatus = "Searching…";
        try
        {
            var result = await _explorer.SearchAsync(
                root,
                new WorkspaceSearchRequest(
                    query,
                    Path: null,
                    FilePattern: SearchFilePattern.Trim(),
                    CaseSensitive: SearchCaseSensitive,
                    UseRegex: SearchUseRegex,
                    IncludeIgnored: false,
                    MaxResults: WorkspaceExplorerService.MaximumSearchResults));
            if (!string.Equals(root, _workspaceRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            SearchResults.Clear();
            if (!result.Success)
            {
                SearchStatus = result.ErrorMessage ?? "Search failed.";
                return;
            }

            foreach (var match in result.Matches)
            {
                SearchResults.Add(new WorkspaceSearchResultViewModel(match));
            }

            var summary = result.Matches.Count == 0
                ? $"No matches in {result.ScannedFiles} scanned file(s)."
                : $"{result.Matches.Count} match(es) in {result.ScannedFiles} scanned file(s).";
            if (result.Truncated)
            {
                summary += " Result limit reached.";
            }

            if (result.SkippedFiles > 0)
            {
                summary += $" Skipped {result.SkippedFiles} binary, large or unreadable file(s).";
            }

            SearchStatus = summary;
            OnPropertyChanged(nameof(HasSearchResults));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MOSMOS.Tools.WorkspaceAccessException)
        {
            SearchStatus = $"Search failed: {ex.Message}";
        }
        finally
        {
            IsSearching = false;
        }
    }

    public async Task LoadFilesAsync(bool forceRefresh = false)
    {
        var root = _workspaceRoot;
        if (root is null || IsLoadingFiles || (_hasLoadedFiles && !forceRefresh))
        {
            return;
        }

        IsLoadingFiles = true;
        FilesStatus = "Loading files…";
        try
        {
            var result = await _explorer.ListDirectoryAsync(root, ".");
            if (!HasWorkspace || !string.Equals(root, _workspaceRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            FileNodes.Clear();
            if (!result.Success)
            {
                FilesStatus = result.ErrorMessage ?? "Could not read workspace files.";
                return;
            }

            foreach (var entry in result.Entries)
            {
                FileNodes.Add(CreateNode(entry));
            }

            _hasLoadedFiles = true;
            FilesStatus = result.Truncated
                ? $"Showing the first {WorkspaceExplorerService.MaximumDirectoryEntries} entries."
                : $"{result.Entries.Count} item(s) · expand folders to browse";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MOSMOS.Tools.WorkspaceAccessException)
        {
            FilesStatus = $"Could not read workspace files: {ex.Message}";
        }
        finally
        {
            IsLoadingFiles = false;
        }
    }

    public async Task RefreshProblemsAsync(bool forceRefresh = false)
    {
        var root = _workspaceRoot;
        if (root is null || IsLoadingProblems || (_hasLoadedProblems && !forceRefresh))
        {
            return;
        }

        IsLoadingProblems = true;
        ProblemsStatus = "Analyzing C# workspace…";
        try
        {
            var diagnostics = await Task.Run(async () =>
            {
                await _codeIndex.IndexWorkspaceAsync(root).ConfigureAwait(false);
                return _intelligence.GetDiagnostics(root, path: null, limit: 200);
            });
            if (!HasWorkspace || !string.Equals(root, _workspaceRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Problems.Clear();
            foreach (var diagnostic in diagnostics
                         .OrderByDescending(diagnostic => string.Equals(diagnostic.Severity, "Error", StringComparison.OrdinalIgnoreCase))
                         .ThenBy(diagnostic => diagnostic.Path, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(diagnostic => diagnostic.Line))
            {
                var relative = NormalizeDiagnosticPath(root, diagnostic.Path);
                Problems.Add(new WorkspaceProblemViewModel(diagnostic, relative));
            }

            _hasLoadedProblems = true;
            var errors = Problems.Count(problem => problem.IsError);
            var warnings = Problems.Count - errors;
            ProblemsStatus = Problems.Count == 0
                ? "No C# errors or warnings found in the workspace analysis."
                : $"{errors} error(s), {warnings} warning(s) · build_project is authoritative";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Workspace problems refresh failed.");
            ProblemsStatus = $"Could not analyze the workspace: {ex.Message}";
        }
        finally
        {
            IsLoadingProblems = false;
        }
    }

    public bool HasSearchResults => SearchResults.Count > 0;

    private WorkspaceTreeNodeViewModel CreateNode(WorkspaceExplorerEntry entry)
    {
        var node = new WorkspaceTreeNodeViewModel(
            entry.Name,
            entry.RelativePath,
            entry.IsDirectory,
            entry.SizeBytes,
            LoadChildrenAsync);
        if (entry.IsDirectory)
        {
            node.AddPlaceholder();
        }

        return node;
    }

    private async Task LoadChildrenAsync(WorkspaceTreeNodeViewModel node)
    {
        var root = _workspaceRoot;
        if (root is null || node.IsLoadingChildren || node.HasLoadedChildren)
        {
            return;
        }

        node.IsLoadingChildren = true;
        try
        {
            var result = await _explorer.ListDirectoryAsync(root, node.RelativePath);
            if (!HasWorkspace || !string.Equals(root, _workspaceRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            node.ClearChildren();
            if (!result.Success)
            {
                node.HasLoadedChildren = true;
                FilesStatus = result.ErrorMessage ?? $"Could not read '{node.RelativePath}'.";
                return;
            }

            foreach (var entry in result.Entries)
            {
                node.Children.Add(CreateNode(entry));
            }

            node.HasLoadedChildren = true;
            if (result.Truncated)
            {
                FilesStatus = $"'{node.RelativePath}' shows the first {WorkspaceExplorerService.MaximumDirectoryEntries} entries.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MOSMOS.Tools.WorkspaceAccessException)
        {
            node.ClearChildren();
            node.HasLoadedChildren = true;
            FilesStatus = $"Could not read '{node.RelativePath}': {ex.Message}";
        }
        finally
        {
            node.IsLoadingChildren = false;
        }
    }

    private void OpenNode(WorkspaceTreeNodeViewModel node)
    {
        if (node.IsPlaceholder)
        {
            return;
        }

        if (node.IsDirectory)
        {
            node.IsExpanded = !node.IsExpanded;
            return;
        }

        OpenFile(node.RelativePath, line: null);
    }

    private void OpenFile(string? relativePath, int? line)
    {
        if (!HasWorkspace || string.IsNullOrWhiteSpace(relativePath))
        {
            return;
        }

        OpenFileRequested?.Invoke(this, new WorkspaceOpenRequest(relativePath.Replace('\\', '/'), line));
    }

    private void AttachFile(string relativePath)
    {
        if (HasWorkspace && !string.IsNullOrWhiteSpace(relativePath))
        {
            AttachFileRequested?.Invoke(this, relativePath.Replace('\\', '/'));
        }
    }

    private static string NormalizeDiagnosticPath(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            if (Path.IsPathRooted(path))
            {
                var relative = Path.GetRelativePath(root, path);
                if (!relative.StartsWith("..", StringComparison.Ordinal))
                {
                    return relative.Replace('\\', '/');
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Fall back to the analyzer-supplied path.
        }

        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    private void RaiseCommandStates()
    {
        _refreshFilesCommand.RaiseCanExecuteChanged();
        _searchCommand.RaiseCanExecuteChanged();
        _refreshProblemsCommand.RaiseCanExecuteChanged();
        _openNodeCommand.RaiseCanExecuteChanged();
        _attachNodeCommand.RaiseCanExecuteChanged();
        _openSearchMatchCommand.RaiseCanExecuteChanged();
        _attachSearchMatchCommand.RaiseCanExecuteChanged();
        _openProblemCommand.RaiseCanExecuteChanged();
        _openEditorCommand.RaiseCanExecuteChanged();
    }

    private void HandleError(Exception ex)
    {
        _logger.LogError(ex, "Workspace panel action failed.");
        FilesStatus = $"Workspace panel error: {ex.Message}";
    }
}
