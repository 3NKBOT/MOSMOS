using System.Diagnostics;
using System.Text;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>
/// One collapsible "Thought" block for a single model iteration. Reasoning text is appended while streaming and the
/// label switches to "Thought 1m 27s" once the turn finishes.
/// </summary>
public sealed class ThinkingTraceViewModel : ChatTraceItem
{
    private readonly StringBuilder _text = new();
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private string _textValue = string.Empty;
    private string _label = "Thought";
    private bool _isExpanded;
    private bool _isComplete;

    public ThinkingTraceViewModel(int iteration)
    {
        Iteration = iteration;
    }

    public int Iteration { get; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public string Text
    {
        get => _textValue;
        private set
        {
            if (SetProperty(ref _textValue, value))
            {
                OnPropertyChanged(nameof(HasText));
            }
        }
    }

    public bool HasText => !string.IsNullOrWhiteSpace(Text);

    public string Label
    {
        get => _label;
        private set => SetProperty(ref _label, value);
    }

    public bool IsComplete
    {
        get => _isComplete;
        private set => SetProperty(ref _isComplete, value);
    }

    public void Append(string delta)
    {
        if (string.IsNullOrEmpty(delta) || IsComplete)
        {
            return;
        }

        _text.Append(delta);
        Text = _text.ToString();
    }

    public void Complete()
    {
        if (IsComplete)
        {
            return;
        }

        IsComplete = true;
        _stopwatch.Stop();
        Label = FormatLabel(_stopwatch.Elapsed);
        OnPropertyChanged(nameof(HasText));
    }

    public static string FormatLabel(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 1)
        {
            return "Thought";
        }

        if (elapsed.TotalHours >= 1)
        {
            return $"Thought {(int)elapsed.TotalHours}h {elapsed.Minutes}m {elapsed.Seconds}s";
        }

        if (elapsed.TotalMinutes >= 1)
        {
            return $"Thought {(int)elapsed.TotalMinutes}m {elapsed.Seconds}s";
        }

        return $"Thought {(int)elapsed.TotalSeconds}s";
    }
}
