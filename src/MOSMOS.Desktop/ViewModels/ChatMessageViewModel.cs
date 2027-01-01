using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Localization;
using MOSMOS.Core.Text;
using MOSMOS.Desktop.Services;
using MOSMOS.Models;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>
/// Presentation state for one chat turn. Assistant turns render chronological prose, thoughts, and per-tool rows
/// while streaming, followed by the live operation status row until the result finishes.
/// </summary>
public sealed class ChatMessageViewModel : ObservableObject
{
    private string _content;
    private string _footer;
    private bool _isStreaming;
    private bool _isError;
    private AgentOperation _loaderOperation = AgentOperation.Thinking;
    private ToolIconVisual _loaderVisual = ToolIconVisuals.ForOperation(AgentOperation.Thinking);
    private Geometry _loaderGlyph = ToolIconVisuals.ForOperation(AgentOperation.Thinking).Glyph;
    private Brush _loaderBrush = ToolIconVisuals.ForOperation(AgentOperation.Thinking).Stroke;
    private Brush _loaderBadgeBrush = ToolIconVisuals.ForOperation(AgentOperation.Thinking).Badge;
    private string _loaderLabel = AgentOperationResolver.Label(AgentOperation.Thinking);
    private string _loaderDetail = string.Empty;
    private IReadOnlyList<string> _includedFiles = [];
    private IReadOnlyList<ImageAttachment> _images = [];
    private readonly HashSet<ToolActivityViewModel> _observedTools = [];
    private bool _isToolListExpanded;
    private bool _hasToolActivities;
    private string _toolSummaryText = string.Empty;
    private bool _hasToolFailures;
    private string _toolFailureText = string.Empty;
    private bool _hasRunActivities;
    private readonly Stopwatch _runStopwatch = new();
    private DispatcherTimer? _runTimer;

    public ChatMessageViewModel(ChatRole role, string content, string footer, bool isStreaming = false)
    {
        Role = role;
        _content = content ?? string.Empty;
        _footer = footer ?? string.Empty;
        _isStreaming = isStreaming;
        _isToolListExpanded = isStreaming;
        Activities.CollectionChanged += OnActivitiesChanged;
        Changes.CollectionChanged += OnChangesChanged;
        if (isStreaming)
        {
            StartRunClock();
        }
    }

    public ChatRole Role { get; }

    // Compact record of actual tool activity, retained when the chat is reopened.
    public string? WorkSummary { get; set; }

    /// <summary>Chronological thinking blocks and tool calls for an assistant turn.</summary>
    public ObservableCollection<ChatTraceItem> Activities { get; } = [];

    /// <summary>Todo-list cards for this turn, shown above the foldable tool section.</summary>
    public ObservableCollection<ChatTraceItem> TodoActivities { get; } = [];

    /// <summary>Remaining non-tool trace items (prose, thoughts, steering), rendered in timeline order.</summary>
    public ObservableCollection<ChatTraceItem> Timeline { get; } = [];

    /// <summary>Tool rows for this turn, grouped under the fold header directly below the todo list.</summary>
    public ObservableCollection<ToolActivityViewModel> ToolActivities { get; } = [];

    /// <summary>Chronological activity log (thoughts and tool calls) rendered under the run header.</summary>
    public ObservableCollection<ChatTraceItem> RunActivities { get; } = [];

    /// <summary>True when the turn has at least one thought or tool call to show in the activity log.</summary>
    public bool HasRunActivities
    {
        get => _hasRunActivities;
        private set => SetProperty(ref _hasRunActivities, value);
    }

    /// <summary>Whether the individual tool rows are unfolded under the turn's activity summary.</summary>
    public bool IsToolListExpanded
    {
        get => _isToolListExpanded;
        set => SetProperty(ref _isToolListExpanded, value);
    }

    public bool HasToolActivities
    {
        get => _hasToolActivities;
        private set => SetProperty(ref _hasToolActivities, value);
    }

    /// <summary>One-line summary of the turn's file edits and commands, shown as the fold header.</summary>
    public string ToolSummaryText
    {
        get => _toolSummaryText;
        private set => SetProperty(ref _toolSummaryText, value);
    }

    public bool HasToolFailures
    {
        get => _hasToolFailures;
        private set => SetProperty(ref _hasToolFailures, value);
    }

    public string ToolFailureText
    {
        get => _toolFailureText;
        private set => SetProperty(ref _toolFailureText, value);
    }

    /// <summary>Recomputes the localized activity summary, for example after a language change.</summary>
    public void RefreshToolSummary()
    {
        foreach (var tool in ToolActivities)
        {
            tool.RefreshLanguage();
        }

        RebuildToolSummary();
    }

    /// <summary>Elapsed run time formatted like "1m 8s"; stays at the final duration after the turn ends.</summary>
    public string RunDurationText => FormatDuration(_runStopwatch.Elapsed);

    /// <summary>Header for the activity log: "Running · 1m 8s" while streaming, then the tool summary.</summary>
    public string ActivityHeaderText
    {
        get
        {
            var language = LocalizationService.ActiveLanguage;
            if (IsStreaming)
            {
                return $"{UiTextCatalog.Get(language, "Loc.Activity.Running")} · {RunDurationText}";
            }

            if (!string.IsNullOrEmpty(ToolSummaryText))
            {
                return ToolSummaryText;
            }

            return UiTextCatalog.Get(language, "Loc.Activity.Thought");
        }
    }

    public static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
        {
            return $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m {elapsed.Seconds}s";
        }

        if (elapsed.TotalMinutes >= 1)
        {
            return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s";
        }

        return $"{(int)elapsed.TotalSeconds}s";
    }

    private void StartRunClock()
    {
        if (!_runStopwatch.IsRunning)
        {
            _runStopwatch.Start();
        }

        if (_runTimer is null)
        {
            _runTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _runTimer.Tick += (_, _) =>
            {
                OnPropertyChanged(nameof(RunDurationText));
                OnPropertyChanged(nameof(ActivityHeaderText));
            };
        }

        _runTimer.Start();
    }

    private void StopRunClock()
    {
        _runStopwatch.Stop();
        _runTimer?.Stop();
        OnPropertyChanged(nameof(RunDurationText));
        OnPropertyChanged(nameof(ActivityHeaderText));
    }

    /// <summary>File changes recorded for an assistant turn, newest first, each reviewable and undoable.</summary>
    public ObservableCollection<ChangeReviewItemViewModel> Changes { get; } = [];

    public bool HasChanges => Changes.Count > 0;

    public bool IsUser => Role == ChatRole.User;

    public bool IsAssistant => Role == ChatRole.Assistant;

    public string Content
    {
        get => _content;
        set => SetProperty(ref _content, value ?? string.Empty);
    }

    /// <summary>Full prompt text sent to the model for this turn, including any attached file contents. Null uses <see cref="Content"/>.</summary>
    public string? ContextContent { get; set; }

    /// <summary>Workspace-relative paths, or absolute paths for external attachments, recorded for this user turn.</summary>
    public IReadOnlyList<string> IncludedFiles
    {
        get => _includedFiles;
        set
        {
            _includedFiles = value ?? [];
            OnPropertyChanged(nameof(HasIncludedFiles));
            OnPropertyChanged(nameof(DisplayFiles));
            OnPropertyChanged(nameof(HasDisplayFiles));
        }
    }

    public bool HasIncludedFiles => IncludedFiles.Count > 0;

    /// <summary>Attached paths that are not images; images render as thumbnails instead of file chips.</summary>
    public IReadOnlyList<string> DisplayFiles =>
        IncludedFiles.Where(path => !FileReference.LooksLikeImage(path)).ToArray();

    public bool HasDisplayFiles => DisplayFiles.Count > 0;

    /// <summary>Images attached to this user turn. Retained in memory for follow-up turns in the same session.</summary>
    public IReadOnlyList<ImageAttachment> Images
    {
        get => _images;
        set => _images = value ?? [];
    }

    /// <summary>Decoded thumbnails and full-size images shown in the user bubble.</summary>
    public ObservableCollection<ChatImageViewModel> ImagePreviews { get; } = [];

    public bool HasImagePreviews => ImagePreviews.Count > 0;

    /// <summary>Replaces the turn's images and rebuilds their chat previews.</summary>
    public void SetImages(IReadOnlyList<ImageAttachment>? attachments)
    {
        Images = attachments ?? [];
        ImagePreviews.Clear();
        foreach (var attachment in Images)
        {
            var preview = ChatImageViewModel.TryCreate(attachment);
            if (preview is not null)
            {
                ImagePreviews.Add(preview);
            }
        }

        OnPropertyChanged(nameof(HasImagePreviews));
    }

    /// <summary>Adds one image (for example while restoring previews from history) with its preview.</summary>
    public void AddImage(ImageAttachment attachment, string? fullPath = null)
    {
        Images = [.. Images, attachment];
        var preview = ChatImageViewModel.TryCreate(attachment, fullPath);
        if (preview is not null)
        {
            ImagePreviews.Add(preview);
            OnPropertyChanged(nameof(HasImagePreviews));
        }
    }

    /// <summary>True when this user turn was sent in plan mode (read-only planning).</summary>
    public bool PlanMode { get; set; }

    /// <summary>Adds a compact record of a steering instruction queued while the agent was running.</summary>
    public void AddSteering(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        Activities.Add(new SteeringTraceViewModel(text.Trim()));
        while (Activities.Count > 400)
        {
            Activities.RemoveAt(0);
        }
    }

    public bool HasSteering(string text) => Activities
        .OfType<SteeringTraceViewModel>()
        .Any(item => string.Equals(item.Text, text.Trim(), StringComparison.Ordinal));

    public bool HasTimelineText => Activities.OfType<TextTraceViewModel>().Any();

    public TodoListTraceViewModel GetOrCreateTodoList()
    {
        var todo = Activities.OfType<TodoListTraceViewModel>().LastOrDefault();
        if (todo is not null)
        {
            return todo;
        }

        todo = new TodoListTraceViewModel();
        Activities.Insert(0, todo);
        return todo;
    }

    public string Footer
    {
        get => _footer;
        set => SetProperty(ref _footer, value ?? string.Empty);
    }

    public bool IsStreaming
    {
        get => _isStreaming;
        set
        {
            if (SetProperty(ref _isStreaming, value))
            {
                if (value)
                {
                    StartRunClock();
                }
                else
                {
                    StopRunClock();
                }

                OnPropertyChanged(nameof(ShowActivityStatus));
                OnPropertyChanged(nameof(ActivityHeaderText));
            }
        }
    }

    public bool IsError
    {
        get => _isError;
        set => SetProperty(ref _isError, value);
    }

    /// <summary>Operation currently shown by the in-chat loader. Changes as the agent moves between tools and phases.</summary>
    public AgentOperation LoaderOperation => _loaderOperation;

    /// <summary>
    /// Colored outline glyph for the active operation or exact tool; the ring and the glyph both rotate while
    /// <see cref="IsStreaming"/> is true.
    /// </summary>
    public Geometry LoaderGlyph => _loaderGlyph;

    /// <summary>Accent color for <see cref="LoaderGlyph"/>.</summary>
    public Brush LoaderBrush => _loaderBrush;

    /// <summary>Tinted circular badge behind <see cref="LoaderGlyph"/>, derived from the accent color.</summary>
    public Brush LoaderBadgeBrush => _loaderBadgeBrush;

    public string LoaderLabel => _loaderLabel;

    public string LoaderDetail => _loaderDetail;

    public bool HasLoaderDetail => !string.IsNullOrEmpty(_loaderDetail);

    /// <summary>True while the live agent-status row (rotating ring, operation glyph, label) should be visible.</summary>
    public bool ShowActivityStatus => IsStreaming && !HasTimelineText;

    /// <summary>
    /// Updates the operation-aware agent status without touching unrelated message state. The status row is rendered
    /// after the trace while the turn is streaming and hidden while answer text streams. When the event carries a
    /// tool name the loader shows that exact tool's icon and color instead of the coarse operation glyph.
    /// </summary>
    public void SetLoader(AgentOperation operation, string? detail = null, string? label = null, string? toolName = null)
    {
        var nextDetail = NormalizeDetail(detail);
        var nextLabel = string.IsNullOrWhiteSpace(label) ? AgentOperationResolver.Label(operation) : label.Trim();
        var nextVisual = ToolIconVisuals.Resolve(operation, toolName);

        if (_loaderOperation != operation)
        {
            _loaderOperation = operation;
            OnPropertyChanged(nameof(LoaderOperation));
        }

        if (!ReferenceEquals(_loaderVisual, nextVisual))
        {
            _loaderVisual = nextVisual;
            _loaderGlyph = nextVisual.Glyph;
            _loaderBrush = nextVisual.Stroke;
            _loaderBadgeBrush = nextVisual.Badge;
            OnPropertyChanged(nameof(LoaderGlyph));
            OnPropertyChanged(nameof(LoaderBrush));
            OnPropertyChanged(nameof(LoaderBadgeBrush));
        }

        if (!string.Equals(_loaderLabel, nextLabel, StringComparison.Ordinal))
        {
            _loaderLabel = nextLabel;
            OnPropertyChanged(nameof(LoaderLabel));
        }

        if (!string.Equals(_loaderDetail, nextDetail, StringComparison.Ordinal))
        {
            _loaderDetail = nextDetail;
            OnPropertyChanged(nameof(LoaderDetail));
            OnPropertyChanged(nameof(HasLoaderDetail));
        }
    }

    private static string NormalizeDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return string.Empty;
        }

        var collapsed = string.Join(" ", detail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= 120 ? collapsed : collapsed[..119] + "…";
    }

    public void AppendText(string delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        Content += delta;
        var block = Activities.LastOrDefault() as TextTraceViewModel;
        if (block is null)
        {
            block = new TextTraceViewModel();
            Activities.Add(block);
        }
        block.Append(delta);
    }

    /// <summary>Appends reasoning text into the current iteration's collapsible Thought block.</summary>
    public ThinkingTraceViewModel AppendReasoning(int iteration, string delta)
    {
        var block = Activities
            .OfType<ThinkingTraceViewModel>()
            .LastOrDefault(item => item.Iteration == iteration && !item.IsComplete);
        if (block is null)
        {
            block = new ThinkingTraceViewModel(iteration);
            Activities.Add(block);
        }

        block.Append(delta);
        return block;
    }

    /// <summary>Closes any open thought block (for an iteration or for every iteration when null).</summary>
    public void CompleteThinking(int? iteration = null)
    {
        foreach (var block in Activities.OfType<ThinkingTraceViewModel>())
        {
            if (iteration is null || block.Iteration == iteration.Value)
            {
                block.Complete();
            }
        }
    }

    public ToolActivityViewModel? FindToolActivity(string key) =>
        Activities.OfType<ToolActivityViewModel>().LastOrDefault(item => string.Equals(item.Key, key, StringComparison.Ordinal));

    private void OnActivitiesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var tool in _observedTools)
            {
                tool.PropertyChanged -= OnToolActivityPropertyChanged;
            }

            _observedTools.Clear();
        }
        else
        {
            if (e.OldItems is not null)
            {
                foreach (var item in e.OldItems)
                {
                    if (item is ToolActivityViewModel tool && _observedTools.Remove(tool))
                    {
                        tool.PropertyChanged -= OnToolActivityPropertyChanged;
                    }
                }
            }

            if (e.NewItems is not null)
            {
                foreach (var item in e.NewItems)
                {
                    if (item is ToolActivityViewModel tool && _observedTools.Add(tool))
                    {
                        tool.PropertyChanged += OnToolActivityPropertyChanged;
                    }
                }
            }
        }

        foreach (var tool in Activities.OfType<ToolActivityViewModel>())
        {
            if (_observedTools.Add(tool))
            {
                tool.PropertyChanged += OnToolActivityPropertyChanged;
            }
        }

        RebuildTimelineCollections();
        RebuildToolSummary();
        OnPropertyChanged(nameof(HasTimelineText));
        OnPropertyChanged(nameof(ShowActivityStatus));
    }

    private void RebuildTimelineCollections()
    {
        TodoActivities.Clear();
        Timeline.Clear();
        ToolActivities.Clear();
        RunActivities.Clear();
        foreach (var item in Activities)
        {
            if (item is ToolActivityViewModel tool)
            {
                ToolActivities.Add(tool);
                RunActivities.Add(tool);
            }
            else if (item is ThinkingTraceViewModel thought)
            {
                RunActivities.Add(thought);
            }
            else if (item is TodoListTraceViewModel)
            {
                TodoActivities.Add(item);
            }
            else
            {
                Timeline.Add(item);
            }
        }

        HasRunActivities = RunActivities.Count > 0;
    }

    private void OnToolActivityPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ToolActivityViewModel.Kind)
            or nameof(ToolActivityViewModel.FilePath)
            or nameof(ToolActivityViewModel.Status)
            or nameof(ToolActivityViewModel.ToolName)
            or nameof(ToolActivityViewModel.IsSpeculative))
        {
            RebuildToolSummary();
        }
    }

    private void RebuildToolSummary()
    {
        var tools = Activities.OfType<ToolActivityViewModel>().ToArray();
        HasToolActivities = tools.Length > 0;
        ToolSummaryText = ToolActivitySummary.Format(tools);
        ToolFailureText = ToolActivitySummary.FormatFailures(tools);
        HasToolFailures = ToolFailureText.Length > 0;
        OnPropertyChanged(nameof(ActivityHeaderText));
    }

    private void OnChangesChanged(object? sender, NotifyCollectionChangedEventArgs e) => OnPropertyChanged(nameof(HasChanges));
}
