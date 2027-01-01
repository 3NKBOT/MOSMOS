using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Localization;
using MOSMOS.Core.Text;
using MOSMOS.Desktop.Services;
using MOSMOS.Models;

namespace MOSMOS.Desktop.ViewModels;

public enum ToolKind
{
    Edit,
    Delete,
    Shell,
    Read,
    Search,
    List,
    Info,
    Other,
}

/// <summary>
/// Presentation state for one tool call the agent requested, from request to result or rejection. Exposes parsed
/// path/command/diff statistics and a vector icon so each tool kind renders as its own Codex-style trace row.
/// </summary>
public sealed partial class ToolActivityViewModel : ChatTraceItem
{
    public const string StatusPreparing = "Preparing";
    public const string StatusRequested = "Requested";
    public const string StatusRunning = "Running";
    public const string StatusSucceeded = "Succeeded";
    public const string StatusFailed = "Failed";
    public const string StatusRejected = "Rejected";

    private string _status = StatusRequested;
    private string _argumentsText;
    private string _argumentsFull;
    private string _streamingArguments = string.Empty;
    private bool _requested;
    private string _resultSummary = "Waiting to run…";
    private string _resultPreview = string.Empty;
    private string _metaText;
    private bool _isExpanded;
    private ToolKind _kind;
    private string _actionLabel = "Tool";
    private string _primaryText = string.Empty;
    private string _filePath = string.Empty;
    private string _commandText = string.Empty;
    private int _addedLines;
    private int _removedLines;
    private Geometry _iconGeometry = ToolIconVisuals.ForToolName(null).Glyph;
    private Brush _iconBrush = ToolIconVisuals.ForToolName(null).Stroke;
    private Brush _iconBadgeBrush = ToolIconVisuals.ForToolName(null).Badge;
    private Brush _iconBadgeBorderBrush = ToolIconVisuals.ForToolName(null).BadgeBorder;
    private string _previewLanguage = string.Empty;
    private bool _isReadFilePreview;
    private string _liveOutput = string.Empty;

    private const int PreviewLength = 180;

    private static readonly HashSet<string> PreviewableTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "read_file", "read_symbol", "edit_file", "create_file", "write_file", "replace_text", "apply_patch", "delete_file",
    };

    public ToolActivityViewModel(string key, string toolName, string argumentsJson, int iteration, string? callId = null)
    {
        Key = key;
        ToolName = toolName;
        CallId = callId ?? string.Empty;
        _argumentsFull = argumentsJson ?? "{}";
        _argumentsText = Truncate(_argumentsFull, 320);
        _metaText = $"iteration {iteration} · requested";
        Iteration = iteration;
        ApplyKind(toolName);
        ApplyArguments(_argumentsFull);
    }

    public string Key { get; private set; }

    /// <summary>True for a provisional "Creating file" row inferred from model reasoning before the tool call arrives.</summary>
    public bool IsSpeculative { get; set; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public string ToolName { get; private set; }

    /// <summary>Provider call id, used to correlate a streamed pending row with the final tool call.</summary>
    public string CallId { get; private set; }

    public int Iteration { get; private set; }

    public ToolKind Kind
    {
        get => _kind;
        private set
        {
            if (SetProperty(ref _kind, value))
            {
                OnPropertyChanged(nameof(IsCard));
                OnPropertyChanged(nameof(IsFileEdit));
                OnPropertyChanged(nameof(IsShell));
            }
        }
    }

    /// <summary>File edits/deletions render as outlined cards; other tools render as compact inline rows.</summary>
    public bool IsCard => Kind is ToolKind.Edit or ToolKind.Delete;

    public bool IsFileEdit => Kind == ToolKind.Edit;

    public bool IsShell => Kind == ToolKind.Shell;

    public string ActionLabel
    {
        get => _actionLabel;
        private set
        {
            if (SetProperty(ref _actionLabel, value))
            {
                OnPropertyChanged(nameof(HeaderText));
                OnPropertyChanged(nameof(TraceLabel));
                OnPropertyChanged(nameof(TracePreview));
            }
        }
    }

    public string PrimaryText
    {
        get => _primaryText;
        private set
        {
            if (SetProperty(ref _primaryText, value))
            {
                OnPropertyChanged(nameof(HeaderText));
                OnPropertyChanged(nameof(TracePreview));
            }
        }
    }

    public string FilePath
    {
        get => _filePath;
        private set
        {
            if (SetProperty(ref _filePath, value))
            {
                OnPropertyChanged(nameof(CanOpenPreview));
                OnPropertyChanged(nameof(HeaderText));
                OnPropertyChanged(nameof(TracePreview));
            }
        }
    }

    /// <summary>Past-tense activity caption for the trace row; shell commands use localized wording.</summary>
    public string TraceLabel => Kind == ToolKind.Shell ? ShellTraceLabel() : ActionLabel;

    /// <summary>Collapsed single-line preview of the tool's target shown beside <see cref="TraceLabel"/>.</summary>
    public string TracePreview => CollapsePreview(HeaderText);

    public override bool IsTraceRunning => IsRunning;

    public override bool IsTraceSuccess => IsSuccess;

    public override bool IsTraceFailure => IsFailure;

    public void RefreshLanguage() => OnPropertyChanged(nameof(TraceLabel));

    private string ShellTraceLabel()
    {
        var key = Status switch
        {
            StatusSucceeded => "Loc.Activity.Shell.Ran",
            StatusFailed => "Loc.Activity.Shell.Failed",
            StatusRejected => "Loc.Activity.Shell.Rejected",
            StatusRunning or StatusPreparing => "Loc.Activity.Shell.Running",
            _ => "Loc.Activity.Shell.Pending",
        };
        return UiTextCatalog.Get(LocalizationService.ActiveLanguage, key);
    }

    private static string CollapsePreview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var collapsed = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= PreviewLength ? collapsed : collapsed[..(PreviewLength - 1)] + "…";
    }

    /// <summary>Header shown on a file card; falls back to a placeholder while the path is still streaming.</summary>
    public string HeaderText => !string.IsNullOrWhiteSpace(FilePath)
        ? FilePath
        : IsFileCreation
            ? "Creating file…"
            : !string.IsNullOrWhiteSpace(PrimaryText) ? PrimaryText : ActionLabel;

    private bool IsFileCreation =>
        string.Equals(ToolName, "create_file", StringComparison.OrdinalIgnoreCase)
        || string.Equals(ToolName, "write_file", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when this call names a file the side preview panel can display.</summary>
    public bool CanOpenPreview => !string.IsNullOrWhiteSpace(FilePath) && PreviewableTools.Contains(ToolName);

    /// <summary>Images returned by the tool, such as capture_screen screenshots, rendered under the result.</summary>
    public ObservableCollection<ChatImageViewModel> Images { get; } = [];

    public bool HasImages => Images.Count > 0;

    private void ClearImages()
    {
        if (Images.Count == 0)
        {
            return;
        }

        Images.Clear();
        OnPropertyChanged(nameof(HasImages));
    }

    public string CommandText
    {
        get => _commandText;
        private set => SetProperty(ref _commandText, value);
    }

    public Geometry IconGeometry
    {
        get => _iconGeometry;
        private set => SetProperty(ref _iconGeometry, value);
    }

    public Brush IconBrush
    {
        get => _iconBrush;
        private set => SetProperty(ref _iconBrush, value);
    }

    /// <summary>Tinted background for the icon badge, derived from the tool's accent color.</summary>
    public Brush IconBadgeBrush
    {
        get => _iconBadgeBrush;
        private set => SetProperty(ref _iconBadgeBrush, value);
    }

    /// <summary>Soft border for the icon badge, derived from the tool's accent color.</summary>
    public Brush IconBadgeBorderBrush
    {
        get => _iconBadgeBorderBrush;
        private set => SetProperty(ref _iconBadgeBorderBrush, value);
    }

    public int AddedLines
    {
        get => _addedLines;
        private set
        {
            if (SetProperty(ref _addedLines, value))
            {
                OnPropertyChanged(nameof(HasAddedLines));
                OnPropertyChanged(nameof(AddedText));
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
                OnPropertyChanged(nameof(HasRemovedLines));
                OnPropertyChanged(nameof(RemovedText));
            }
        }
    }

    public bool HasAddedLines => AddedLines > 0;

    public bool HasRemovedLines => RemovedLines > 0;

    public string AddedText => AddedLines > 0 ? $"+{AddedLines}" : string.Empty;

    public string RemovedText => RemovedLines > 0 ? $"-{RemovedLines}" : string.Empty;

    public string ArgumentsFull => _argumentsFull;

    public string ArgumentsText
    {
        get => _argumentsText;
        private set => SetProperty(ref _argumentsText, value);
    }

    public string Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(IsPreparing));
                OnPropertyChanged(nameof(IsSuccess));
                OnPropertyChanged(nameof(IsFailure));
                OnPropertyChanged(nameof(IsPending));
                OnPropertyChanged(nameof(IsTraceRunning));
                OnPropertyChanged(nameof(IsTraceSuccess));
                OnPropertyChanged(nameof(IsTraceFailure));
                OnPropertyChanged(nameof(TraceLabel));
            }
        }
    }

    public string StatusLabel => Status switch
    {
        StatusPreparing => IsFileCreation ? "CREATING" : "PREPARING",
        StatusRunning => "RUNNING",
        StatusSucceeded => "SUCCEEDED",
        StatusFailed => "FAILED",
        StatusRejected => "REJECTED",
        _ => "REQUESTED",
    };

    /// <summary>True while waiting on the tool result, including while the model is still streaming the arguments.</summary>
    public bool IsRunning => Status is StatusRunning or StatusPreparing;

    /// <summary>True while the model is still generating this tool call's arguments.</summary>
    public bool IsPreparing => Status == StatusPreparing;

    public bool IsSuccess => Status == StatusSucceeded;

    public bool IsFailure => Status is StatusFailed or StatusRejected;

    public bool IsPending => Status == StatusRequested;

    public string ResultSummary
    {
        get => _resultSummary;
        private set => SetProperty(ref _resultSummary, value);
    }

    public string ResultPreview
    {
        get => _resultPreview;
        private set
        {
            if (SetProperty(ref _resultPreview, value))
            {
                OnPropertyChanged(nameof(HasResultPreview));
            }
        }
    }

    public bool HasResultPreview => !string.IsNullOrEmpty(ResultPreview);

    /// <summary>Canonical language id for the result preview; empty renders the preview as ordinary chat prose.</summary>
    public string PreviewLanguage
    {
        get => _previewLanguage;
        private set => SetProperty(ref _previewLanguage, value);
    }

    /// <summary>True when the preview is a successful read_file result with a "File:" header and "N|" line gutters.</summary>
    public bool IsReadFilePreview
    {
        get => _isReadFilePreview;
        private set => SetProperty(ref _isReadFilePreview, value);
    }

    public string MetaText
    {
        get => _metaText;
        private set => SetProperty(ref _metaText, value);
    }

    /// <summary>
    /// Applies incremental progress while the model is still generating this tool call's arguments, so the trace can
    /// show a pending row (for example "Creating file") with a loading icon before the call is complete.
    /// </summary>
    public void ApplyStreamingProgress(string toolName, string? argumentsFragment, int iteration)
    {
        if (_requested || Status is not (StatusPreparing or StatusRequested))
        {
            return;
        }

        EnterPreparing(toolName, iteration);
        if (!string.IsNullOrEmpty(argumentsFragment))
        {
            _streamingArguments += argumentsFragment;
            var path = TryExtractStreamingPath(_streamingArguments);
            if (!string.IsNullOrWhiteSpace(path))
            {
                FilePath = path;
                PrimaryText = path;
            }
        }
    }

    /// <summary>
    /// Shows a provisional creating-file row while the model is still reasoning/generating the tool call arguments.
    /// Providers such as Ollama do not stream partial tool arguments, so the UI infers intent from the reasoning text.
    /// </summary>
    public void ApplySpeculativeProgress(string toolName, string? path, int iteration)
    {
        if (_requested || Status is not (StatusPreparing or StatusRequested))
        {
            return;
        }

        EnterPreparing(toolName, iteration);
        MetaText = $"iteration {iteration} · writing file";
        if (!string.IsNullOrWhiteSpace(path))
        {
            FilePath = path;
            PrimaryText = path;
        }
    }

    private void EnterPreparing(string toolName, int iteration)
    {
        Iteration = iteration;
        UpdateToolName(toolName);

        if (Status == StatusPreparing)
        {
            return;
        }

        _streamingArguments = string.Empty;
        _liveOutput = string.Empty;
        ClearImages();
        Status = StatusPreparing;
        ResultSummary = IsFileCreation ? "Creating file…" : "Preparing the tool call…";
        ResultPreview = string.Empty;
        PreviewLanguage = string.Empty;
        IsReadFilePreview = false;
        AddedLines = 0;
        RemovedLines = 0;
        MetaText = $"iteration {iteration} · receiving arguments";
    }

    /// <summary>Promotes a speculative row to the real tool call so the pending card becomes the executed card.</summary>
    public void Adopt(string key, string toolName, string callId)
    {
        Key = key;
        CallId = callId;
        IsSpeculative = false;
        _requested = false;
        _streamingArguments = string.Empty;
        UpdateToolName(toolName);
    }

    /// <summary>Updates the tool name while the call is still being streamed (names can arrive in fragments).</summary>
    public void UpdateToolName(string? toolName)
    {
        var name = toolName?.Trim() ?? string.Empty;
        if (name.Length == 0 || string.Equals(name, ToolName, StringComparison.Ordinal))
        {
            return;
        }

        ToolName = name;
        ApplyKind(name);
        OnPropertyChanged(nameof(ToolName));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(HeaderText));
    }

    public void MarkRequested(string argumentsJson, int iteration)
    {
        _requested = true;
        _streamingArguments = string.Empty;
        Iteration = iteration;
        SetArguments(argumentsJson);
        Status = StatusRequested;
        _liveOutput = string.Empty;
        ClearImages();
        ResultSummary = "Waiting to run…";
        ResultPreview = string.Empty;
        PreviewLanguage = string.Empty;
        IsReadFilePreview = false;
        AddedLines = 0;
        RemovedLines = 0;
        MetaText = $"iteration {iteration} · requested";
    }

    public void MarkRunning(int iteration)
    {
        Iteration = iteration;
        Status = StatusRunning;
        _liveOutput = string.Empty;
        ClearImages();
        ResultSummary = "Executing…";
        ResultPreview = string.Empty;
        PreviewLanguage = string.Empty;
        IsReadFilePreview = false;
        MetaText = $"iteration {iteration} · running";
        if (ToolName == "delegate_subagents") IsExpanded = true;
    }

    public void ReportSubagentProgress(string message)
    {
        ResultSummary = message;
        ResultPreview = Truncate(ResultPreview + (ResultPreview.Length == 0 ? "" : "\n") + message, 1600);
    }

    /// <summary>Appends one streamed process output line to the live preview and expands the running row.</summary>
    public void ReportOutputProgress(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var line = message.TrimEnd();
        if (line.Length > 400)
        {
            line = line[..400] + "…";
        }

        _liveOutput = _liveOutput.Length == 0 ? line : _liveOutput + "\n" + line;
        if (_liveOutput.Length > 1600)
        {
            _liveOutput = "…" + _liveOutput[^1599..];
        }

        ResultSummary = "Streaming output…";
        ResultPreview = _liveOutput;
        PreviewLanguage = string.Empty;
        IsReadFilePreview = false;
        MetaText = $"iteration {Iteration} · streaming output";
        if (Status == StatusRunning)
        {
            IsExpanded = true;
        }
    }

    public void Complete(ToolResult result, TimeSpan elapsed, int iteration)
    {
        ArgumentNullException.ThrowIfNull(result);
        Iteration = iteration;
        _liveOutput = string.Empty;
        Status = result.Success ? StatusSucceeded : StatusFailed;
        ResultSummary = !string.IsNullOrWhiteSpace(result.Summary)
            ? result.Summary
            : result.Success ? "Completed" : "The tool call failed.";
        ResultPreview = result.Success
            ? Truncate(result.Content, 1600)
            : Truncate(result.Content, 800);
        IsReadFilePreview = result.Success && string.Equals(ToolName, "read_file", StringComparison.OrdinalIgnoreCase);
        PreviewLanguage = result.Success
            ? IsReadFilePreview
                ? SyntaxHighlighter.LanguageFromPath(FilePath)
                : IsCard ? "diff" : string.Empty
            : string.Empty;
        MetaText = $"iteration {iteration} · {elapsed.TotalMilliseconds:0} ms";

        if (result.Success && IsCard)
        {
            var (added, removed) = ParseDiffStats(result.Content);
            AddedLines = added;
            RemovedLines = removed;
        }

        if (result.Images is { Count: > 0 } images)
        {
            foreach (var attachment in images)
            {
                var preview = ChatImageViewModel.TryCreate(attachment);
                if (preview is not null)
                {
                    Images.Add(preview);
                }
            }

            if (Images.Count > 0)
            {
                OnPropertyChanged(nameof(HasImages));
                IsExpanded = true;
            }
        }
    }

    public void Reject(ToolResult result, int iteration)
    {
        ArgumentNullException.ThrowIfNull(result);
        Iteration = iteration;
        _liveOutput = string.Empty;
        ClearImages();
        Status = StatusRejected;
        ResultSummary = !string.IsNullOrWhiteSpace(result.Summary) ? result.Summary : "The tool call was rejected.";
        ResultPreview = Truncate(result.Content, 800);
        PreviewLanguage = string.Empty;
        IsReadFilePreview = false;
        MetaText = $"iteration {iteration} · rejected before execution";
    }

    private void SetArguments(string argumentsJson)
    {
        _argumentsFull = argumentsJson ?? "{}";
        OnPropertyChanged(nameof(ArgumentsFull));
        ArgumentsText = Truncate(_argumentsFull, 320);
        ApplyArguments(_argumentsFull);
    }

    private void ApplyKind(string toolName)
    {
        var normalized = toolName.Trim().ToLowerInvariant();
        var glyph = ToolGlyphResolver.ForToolName(normalized);
        Kind = glyph switch
        {
            ToolGlyph.CreateFile or ToolGlyph.WriteFile or ToolGlyph.EditFile or ToolGlyph.ReplaceText or ToolGlyph.ApplyPatch => ToolKind.Edit,
            ToolGlyph.DeleteFile => ToolKind.Delete,
            ToolGlyph.RunCommand or ToolGlyph.RunTests or ToolGlyph.BuildProject => ToolKind.Shell,
            ToolGlyph.ReadFile or ToolGlyph.ReadSymbol or ToolGlyph.ReadWebpage => ToolKind.Read,
            ToolGlyph.SearchCode or ToolGlyph.FindDefinition or ToolGlyph.FindReferences or ToolGlyph.CodeDiagnostics or ToolGlyph.RepoMap or ToolGlyph.SearchWeb => ToolKind.Search,
            ToolGlyph.DelegateSubagents or ToolGlyph.ListFiles or ToolGlyph.ProjectStructure => ToolKind.List,
            ToolGlyph.FileInfo or ToolGlyph.UpdateTaskPlan or ToolGlyph.RememberFact or ToolGlyph.AskUser => ToolKind.Info,
            _ => ToolKind.Other,
        };

        var visual = ToolIconVisuals.ForGlyph(glyph);
        ActionLabel = glyph == ToolGlyph.Generic ? toolName : ToolGlyphResolver.Label(glyph);
        IconGeometry = visual.Glyph;
        IconBrush = visual.Stroke;
        IconBadgeBrush = visual.Badge;
        IconBadgeBorderBrush = visual.BadgeBorder;
        OnPropertyChanged(nameof(HeaderText));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(TraceLabel));
        OnPropertyChanged(nameof(TracePreview));
    }

    private static string? TryExtractStreamingPath(string partialArguments)
    {
        var match = StreamingPathPattern().Match(partialArguments);
        if (!match.Success)
        {
            return null;
        }

        var raw = match.Groups[1].Value;
        // A trailing lone backslash is an escape sequence still in flight; drop it until the next fragment arrives.
        if (raw.EndsWith('\\'))
        {
            raw = raw[..^1];
        }

        if (raw.Length == 0)
        {
            return null;
        }

        try
        {
            var decoded = JsonSerializer.Deserialize<string>($"\"{raw}\"");
            return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private void ApplyArguments(string argumentsJson)
    {
        string? path = null;
        string? command = null;
        string? commandArguments = null;
        string? query = null;
        string? symbol = null;
        string? target = null;
        string? configuration = null;
        string? filter = null;
        string? question = null;

        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                path = GetString(root, "path", "file_path", "file", "url");
                command = GetString(root, "command");
                commandArguments = GetString(root, "arguments");
                query = GetString(root, "query", "pattern");
                symbol = GetString(root, "symbol", "name");
                target = GetString(root, "target");
                configuration = GetString(root, "configuration");
                filter = GetString(root, "filter");
                question = GetString(root, "question");
            }
        }
        catch (JsonException)
        {
            // Keep the raw compact argument fallback below.
        }

        FilePath = path ?? string.Empty;
        CommandText = command ?? string.Empty;

        var fallback = CompactArguments(argumentsJson);
        switch (Kind)
        {
            case ToolKind.Shell when string.Equals(ToolName, "run_command", StringComparison.OrdinalIgnoreCase):
                PrimaryText = string.IsNullOrWhiteSpace(command)
                    ? fallback
                    : string.IsNullOrWhiteSpace(commandArguments) ? command : $"{command} {commandArguments}";
                break;

            case ToolKind.Shell when string.Equals(ToolName, "run_tests", StringComparison.OrdinalIgnoreCase):
                PrimaryText = "dotnet test"
                    + (string.IsNullOrWhiteSpace(target) ? string.Empty : $" {target}")
                    + (string.IsNullOrWhiteSpace(filter) ? string.Empty : $" --filter {filter}")
                    + (string.IsNullOrWhiteSpace(configuration) ? string.Empty : $" -c {configuration}");
                break;

            case ToolKind.Shell when string.Equals(ToolName, "build_project", StringComparison.OrdinalIgnoreCase):
                PrimaryText = "dotnet build"
                    + (string.IsNullOrWhiteSpace(target) ? string.Empty : $" {target}")
                    + (string.IsNullOrWhiteSpace(configuration) ? string.Empty : $" -c {configuration}");
                break;

            case ToolKind.Shell:
                PrimaryText = string.IsNullOrWhiteSpace(command) ? fallback : command;
                break;

            case ToolKind.Search:
                PrimaryText = !string.IsNullOrWhiteSpace(query)
                    ? $"\"{query}\""
                    : string.IsNullOrWhiteSpace(symbol) ? fallback : symbol;
                break;

            case ToolKind.List when string.IsNullOrWhiteSpace(path):
                PrimaryText = "workspace";
                break;

            case ToolKind.Info when string.Equals(ToolName, "ask_user", StringComparison.OrdinalIgnoreCase):
                PrimaryText = string.IsNullOrWhiteSpace(question) ? fallback : question;
                break;

            default:
                PrimaryText = !string.IsNullOrWhiteSpace(path) ? path : fallback;
                break;
        }
    }

    private static (int Added, int Removed) ParseDiffStats(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return (0, 0);
        }

        var match = DiffStatsPattern().Match(content);
        if (match.Success
            && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var added)
            && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var removed))
        {
            return (added, removed);
        }

        var addedCount = 0;
        var removedCount = 0;
        foreach (var line in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith('+'))
            {
                addedCount++;
            }
            else if (line.StartsWith('-'))
            {
                removedCount++;
            }
        }

        return (addedCount, removedCount);
    }

    private static string? GetString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text.Trim();
                }
            }
        }

        return null;
    }

    private static string CompactArguments(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson) || argumentsJson.Trim() == "{}")
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var parts = new List<string>();
                foreach (var property in root.EnumerateObject())
                {
                    var value = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()
                        : property.Value.GetRawText();
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        continue;
                    }

                    var compact = value.Replace('\r', ' ').Replace('\n', ' ');
                    parts.Add($"{property.Name}: {(compact.Length > 48 ? compact[..48] + "…" : compact)}");
                    if (parts.Count == 3)
                    {
                        break;
                    }
                }

                if (parts.Count > 0)
                {
                    return string.Join(" · ", parts);
                }
            }
        }
        catch (JsonException)
        {
            // Malformed or partial tool arguments fall back to a plain truncated preview.
        }

        return Truncate(argumentsJson, 120);
    }

    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text ?? string.Empty;
        }

        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "…";
    }

    [GeneratedRegex(@"Lines changed:\s*\+(\d+)\s*-(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex DiffStatsPattern();

    [GeneratedRegex("\"\\s*(?:path|file_path|file)\\s*\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)", RegexOptions.CultureInvariant)]
    private static partial Regex StreamingPathPattern();
}
