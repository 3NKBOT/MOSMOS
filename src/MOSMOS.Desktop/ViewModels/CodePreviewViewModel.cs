using System.IO;
using System.Windows.Input;
using MOSMOS.Core.Text;
using MOSMOS.Tools.Editing;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>
/// Right-side code preview state: a workspace or external file opened from a chat link, or a code block snippet.
/// Loading reuses the same containment, size, binary and encoding checks as the editor and attachments.
/// </summary>
public sealed class CodePreviewViewModel : ObservableObject
{
    private const int MaximumPreviewLines = 2000;

    private readonly WorkspaceEditingService _editing;
    private bool _isOpen;
    private bool _isLoading;
    private string _title = "Preview";
    private string _subtitle = string.Empty;
    private string _language = "plaintext";
    private string _content = string.Empty;
    private string _errorMessage = string.Empty;
    private string _emptyMessage = string.Empty;
    private int? _highlightLine;
    private bool _isExternal;
    private string? _filePath;
    private string? _fullPath;
    private bool _isTruncated;
    private bool _canOpenEditor;
    private int _loadVersion;

    public CodePreviewViewModel(WorkspaceEditingService editing)
    {
        _editing = editing ?? throw new ArgumentNullException(nameof(editing));
        CloseCommand = new RelayCommand(Close);
    }

    public ICommand CloseCommand { get; }

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                NotifyState();
            }
        }
    }

    public string Title
    {
        get => _title;
        private set
        {
            if (SetProperty(ref _title, value))
            {
                OnPropertyChanged(nameof(LanguageLabel));
            }
        }
    }

    public string Subtitle
    {
        get => _subtitle;
        private set => SetProperty(ref _subtitle, value);
    }

    /// <summary>Canonical language id used by <see cref="SyntaxHighlighter"/>.</summary>
    public string Language
    {
        get => _language;
        private set
        {
            if (SetProperty(ref _language, value))
            {
                OnPropertyChanged(nameof(LanguageLabel));
            }
        }
    }

    public string LanguageLabel => SyntaxHighlighter.DisplayName(Language, FilePath ?? Title);

    public string Content
    {
        get => _content;
        private set
        {
            if (SetProperty(ref _content, value))
            {
                NotifyState();
            }
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                NotifyState();
            }
        }
    }

    public string EmptyMessage
    {
        get => _emptyMessage;
        private set => SetProperty(ref _emptyMessage, value);
    }

    /// <summary>1-based line to highlight, when opened from a "path:line" chat link.</summary>
    public int? HighlightLine
    {
        get => _highlightLine;
        private set
        {
            if (SetProperty(ref _highlightLine, value))
            {
                OnPropertyChanged(nameof(HasHighlightLine));
            }
        }
    }

    public bool HasHighlightLine => HighlightLine is not null;

    public bool IsExternal
    {
        get => _isExternal;
        private set => SetProperty(ref _isExternal, value);
    }

    /// <summary>Workspace-relative path of the previewed file, or null for snippets and external files.</summary>
    public string? FilePath
    {
        get => _filePath;
        private set
        {
            if (SetProperty(ref _filePath, value))
            {
                OnPropertyChanged(nameof(LanguageLabel));
            }
        }
    }

    public bool CanOpenEditor
    {
        get => _canOpenEditor;
        private set => SetProperty(ref _canOpenEditor, value);
    }

    /// <summary>Absolute path of the previewed file, or null for snippets.</summary>
    public string? FullPath
    {
        get => _fullPath;
        private set
        {
            if (SetProperty(ref _fullPath, value))
            {
                OnPropertyChanged(nameof(IsHtmlFile));
            }
        }
    }

    public bool IsHtmlFile => BrowserAddressResolver.IsHtmlFile(FullPath);

    public bool IsTruncated
    {
        get => _isTruncated;
        private set
        {
            if (SetProperty(ref _isTruncated, value))
            {
                OnPropertyChanged(nameof(FooterText));
                OnPropertyChanged(nameof(HasFooter));
            }
        }
    }

    public bool HasError => ErrorMessage.Length > 0;

    public bool IsEmpty => !HasError && !IsLoading && Content.Length == 0;

    public bool HasContent => !HasError && !IsLoading && Content.Length > 0;

    public string FooterText => IsTruncated
        ? $"Preview limited to the first {MaximumPreviewLines:N0} lines. Open the file in the source editor for the full content."
        : string.Empty;

    public bool HasFooter => FooterText.Length > 0;

    /// <summary>Shows the panel with instructions when no file or snippet has been previewed yet.</summary>
    public void OpenEmpty()
    {
        _loadVersion++;
        Reset();
        Title = "Preview";
        Subtitle = "Open a file link or a code block from chat";
        EmptyMessage = "Click a file path in chat, a tool's Preview button, or Open preview on a code block to inspect its code here.";
        IsOpen = true;
    }

    public void Close()
    {
        _loadVersion++;
        IsOpen = false;
    }

    public void OpenSnippet(string code, string language, string? title = null)
    {
        _loadVersion++;
        Reset();
        var canonical = SyntaxHighlighter.NormalizeLanguage(language);
        var normalized = NormalizeNewlines(code);
        Title = string.IsNullOrWhiteSpace(title)
            ? $"{SyntaxHighlighter.DisplayName(canonical)} snippet"
            : title.Trim();
        Subtitle = $"Code snippet · {SyntaxHighlighter.DisplayName(canonical)}";
        Language = canonical;
        EmptyMessage = "This code block is empty.";
        ApplyContent(normalized);
        IsOpen = true;
    }

    public async Task OpenFileAsync(string? workspaceRoot, FileReference reference, CancellationToken cancellationToken = default)
    {
        var version = ++_loadVersion;
        var rawPath = reference.Path.Trim();
        Reset();
        Title = FileDisplayName(rawPath);
        Subtitle = rawPath;
        Language = SyntaxHighlighter.LanguageFromPath(rawPath);
        EmptyMessage = "This file is empty.";
        IsLoading = true;
        IsOpen = true;

        try
        {
            if (rawPath.Length == 0)
            {
                Fail("The file path is empty.", rawPath);
                return;
            }

            if (!ExternalAttachmentLoader.TryResolvePath(workspaceRoot, rawPath, out var fullPath, out var resolveError))
            {
                Fail($"'{rawPath}' {resolveError}.", rawPath);
                return;
            }

            var insideWorkspace = workspaceRoot is not null && ExternalAttachmentLoader.IsInsideWorkspace(workspaceRoot, fullPath);
            EditorFileLoadResult load;
            if (insideWorkspace)
            {
                load = await _editing.LoadEditorFileAsync(workspaceRoot!, rawPath, cancellationToken);
            }
            else
            {
                load = await ExternalAttachmentLoader.LoadTextAsync(fullPath, cancellationToken);
            }

            if (version != _loadVersion)
            {
                return;
            }

            if (!load.Success)
            {
                Fail(load.ErrorMessage ?? $"'{rawPath}' could not be loaded.", rawPath);
                return;
            }

            if (!load.Exists)
            {
                Fail($"'{rawPath}' does not exist.", rawPath);
                return;
            }

            var isExternal = !insideWorkspace;
            var normalized = NormalizeNewlines(load.Content ?? string.Empty);
            var lineCount = CountLines(normalized);
            var highlight = reference.Line;
            if (highlight is int requested)
            {
                var lastPreviewLine = Math.Min(lineCount, MaximumPreviewLines);
                highlight = Math.Clamp(requested, 1, Math.Max(1, lastPreviewLine));
            }

            IsLoading = false;
            IsExternal = isExternal;
            FullPath = load.FullPath;
            FilePath = isExternal ? null : string.IsNullOrEmpty(load.RelativePath) ? rawPath : load.RelativePath;
            CanOpenEditor = !isExternal && workspaceRoot is not null && FilePath is not null;
            Title = FileDisplayName(load.FullPath);
            Subtitle = isExternal ? load.FullPath : FilePath ?? rawPath;
            Language = SyntaxHighlighter.LanguageFromPath(load.FullPath);
            ApplyContent(normalized);
            HighlightLine = highlight;
            ErrorMessage = string.Empty;
            NotifyState();
        }
        catch (OperationCanceledException)
        {
            // A newer load or panel close superseded this request; its state update is no longer wanted.
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                Fail(ex.Message, rawPath);
            }
        }
    }

    private void Reset()
    {
        IsLoading = false;
        ErrorMessage = string.Empty;
        EmptyMessage = string.Empty;
        Content = string.Empty;
        HighlightLine = null;
        IsExternal = false;
        FilePath = null;
        FullPath = null;
        CanOpenEditor = false;
        IsTruncated = false;
        Language = "plaintext";
        Title = "Preview";
        Subtitle = string.Empty;
        NotifyState();
    }

    private void ApplyContent(string normalized)
    {
        var lines = normalized.Split('\n');
        if (lines.Length > MaximumPreviewLines)
        {
            Content = string.Join("\n", lines.Take(MaximumPreviewLines));
            IsTruncated = true;
        }
        else
        {
            Content = normalized;
            IsTruncated = false;
        }

        NotifyState();
    }

    private void Fail(string message, string? path)
    {
        IsLoading = false;
        Content = string.Empty;
        HighlightLine = null;
        IsTruncated = false;
        IsExternal = false;
        FilePath = null;
        FullPath = null;
        CanOpenEditor = false;
        ErrorMessage = message;
        Title = string.IsNullOrWhiteSpace(path) ? "Preview" : FileDisplayName(path!);
        Subtitle = path ?? string.Empty;
        IsOpen = true;
        NotifyState();
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(HasFooter));
        OnPropertyChanged(nameof(FooterText));
    }

    private static string NormalizeNewlines(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');

    private static int CountLines(string normalized) =>
        normalized.Length == 0 ? 0 : normalized.Count(ch => ch == '\n') + 1;

    private static string FileDisplayName(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return "Preview";
        }

        var separator = trimmed.LastIndexOfAny(['/', '\\']);
        var name = separator >= 0 ? trimmed[(separator + 1)..] : trimmed;
        return name.Length == 0 ? trimmed : name;
    }
}
