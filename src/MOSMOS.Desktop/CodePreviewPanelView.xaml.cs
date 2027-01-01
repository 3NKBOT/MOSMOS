using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using MOSMOS.Core.Text;
using MOSMOS.Desktop.ViewModels;

namespace MOSMOS.Desktop;

/// <summary>Right-side code preview: syntax-highlighted, line-numbered, no-wrap code with optional highlighted line.</summary>
public partial class CodePreviewPanelView : UserControl
{
    private const double LineHeightPixels = 21.0;
    private const double CharacterWidth = 8.2;
    private const double FontSizeValue = 13.5;

    private CodePreviewViewModel? _viewModel;
    private DispatcherTimer? _copyFeedbackTimer;

    public CodePreviewPanelView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    /// <summary>Raised when the user asks to open the previewed workspace file in the source editor.</summary>
    public event EventHandler? OpenEditorRequested;

    /// <summary>Raised when the user asks to preview an HTML file in the built-in browser.</summary>
    public event EventHandler? OpenInBrowserRequested;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = e.NewValue as CodePreviewViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        Render();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _copyFeedbackTimer?.Stop();
        _copyFeedbackTimer = null;
        CopyButton.Content = "Copy";
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CodePreviewViewModel.Content)
            or nameof(CodePreviewViewModel.Language)
            or nameof(CodePreviewViewModel.HighlightLine)
            or nameof(CodePreviewViewModel.ErrorMessage)
            or nameof(CodePreviewViewModel.IsOpen)
            or nameof(CodePreviewViewModel.IsLoading))
        {
            Render();
        }
    }

    private void Render()
    {
        var viewModel = _viewModel;
        if (viewModel is null || !viewModel.IsOpen || viewModel.IsLoading || viewModel.HasError || viewModel.Content.Length == 0)
        {
            CodeView.Document = CreateEmptyDocument();
            return;
        }

        var document = BuildDocument(viewModel.Content, viewModel.Language, viewModel.HighlightLine, out _);
        CodeView.Document = document;
        var offset = viewModel.HighlightLine is int line ? Math.Max(0, (line - 3) * LineHeightPixels) : 0;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => CodeView.ScrollToVerticalOffset(offset)));
    }

    private static FlowDocument CreateEmptyDocument() => new()
    {
        FontFamily = CodeTheme.MonoFontFamily,
        FontSize = FontSizeValue,
        PagePadding = new Thickness(0),
        PageWidth = 320,
        ColumnWidth = 320,
    };

    private static FlowDocument BuildDocument(string code, string language, int? highlightLine, out int lineCount)
    {
        var lines = SplitLines(code, language);
        lineCount = lines.Count;
        var gutterWidth = Math.Max(3, lines.Count.ToString().Length);
        var maxLineLength = 0;
        foreach (var line in lines)
        {
            var length = 0;
            foreach (var part in line)
            {
                length += DisplayWidth(part.Text);
            }

            if (length > maxLineLength)
            {
                maxLineLength = length;
            }
        }

        var pageWidth = Math.Max(320, (gutterWidth + 2) * CharacterWidth + maxLineLength * CharacterWidth + 44);
        var document = CreateEmptyDocument();
        document.PageWidth = pageWidth;
        document.ColumnWidth = pageWidth;

        for (var index = 0; index < lines.Count; index++)
        {
            var lineNumber = index + 1;
            var isHighlighted = highlightLine == lineNumber;
            var paragraph = new Paragraph
            {
                Margin = new Thickness(0),
                LineHeight = LineHeightPixels,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextIndent = 0,
                Background = isHighlighted ? CodeTheme.HighlightLine : null,
            };

            var gutter = new Run(lineNumber.ToString().PadLeft(gutterWidth) + "  ")
            {
                Foreground = isHighlighted ? CodeTheme.Header : CodeTheme.Gutter,
                FontWeight = isHighlighted ? FontWeights.SemiBold : FontWeights.Normal,
            };
            paragraph.Inlines.Add(gutter);

            if (lines[index].Count == 0)
            {
                paragraph.Inlines.Add(new Run("\u200B"));
            }
            else
            {
                foreach (var part in lines[index])
                {
                    var run = new Run(part.Text);
                    CodeTheme.StyleRun(run, part.Kind);
                    paragraph.Inlines.Add(run);
                }
            }

            document.Blocks.Add(paragraph);
        }

        return document;
    }

    private static List<List<(string Text, CodeTokenKind Kind)>> SplitLines(string code, string language)
    {
        var lines = new List<List<(string Text, CodeTokenKind Kind)>> { new() };
        foreach (var token in SyntaxHighlighter.Tokenize(code, language))
        {
            var text = token.Text;
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            var start = 0;
            while (start < text.Length)
            {
                var newline = text.IndexOf('\n', start);
                if (newline < 0)
                {
                    AddSegment(lines[^1], text[start..], token.Kind);
                    break;
                }

                AddSegment(lines[^1], text[start..newline], token.Kind);
                lines.Add([]);
                start = newline + 1;
            }
        }

        while (lines.Count > 1 && lines[^1].Count == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    private static void AddSegment(List<(string Text, CodeTokenKind Kind)> line, string segment, CodeTokenKind kind)
    {
        var trimmed = segment.TrimEnd('\r');
        if (trimmed.Length > 0)
        {
            line.Add((trimmed, kind));
        }
    }

    private static int DisplayWidth(string text)
    {
        var width = 0;
        foreach (var ch in text)
        {
            width += ch == '\t' ? 4 : 1;
        }

        return width;
    }

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _viewModel.Content.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(_viewModel.Content);
        }
        catch (ExternalException)
        {
            return;
        }

        CopyButton.Content = "Copied";
        _copyFeedbackTimer?.Stop();
        _copyFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _copyFeedbackTimer.Tick += (_, _) =>
        {
            _copyFeedbackTimer?.Stop();
            CopyButton.Content = "Copy";
        };
        _copyFeedbackTimer.Start();
    }

    private void OpenEditorClick(object sender, RoutedEventArgs e) => OpenEditorRequested?.Invoke(this, EventArgs.Empty);

    private void OpenInBrowserClick(object sender, RoutedEventArgs e) => OpenInBrowserRequested?.Invoke(this, EventArgs.Empty);
}
