using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MOSMOS.Core.Text;

namespace MOSMOS.Desktop;

/// <summary>
/// Displays chat text with clickable file paths, bold markup, Codex-style fenced code cards with syntax colours and
/// copy/preview actions, and read-file/tool previews with line-number gutters and syntax colours. Implemented as a
/// read-only <see cref="RichTextBox"/> so text can be selected with the mouse, copied with Ctrl+C, or copied whole
/// from the right-click menu. Rendering only adds colours and controls; the copied text is unchanged.
/// </summary>
public sealed class ChatTextBlock : RichTextBox
{
    private static readonly Regex Tokens = new(
        @"(?<bold>\*\*.+?\*\*|__.+?__)"
        + @"|(?<path>`[^`\r\n]+`"
        + @"|(?:[A-Za-z]:[\\/]|\\\\)[^\s<>|`]+"
        + @"|(?<![\w:/\\])(?:\.\.?[\\/])?(?:[\w.\-]+ \([\w.\- ]+\)[\w.\-]*|[\w.\-]+)(?:[\\/](?:[\w.\-]+ \([\w.\- ]+\)[\w.\-]*|\([^()\r\n]*\)|[\w.\-]+))+(?::\d+(?::\d+)?)?"
        + @"|(?<![\w:/\\])[\w.-]+\.(?:" + FileReference.KnownExtensionPattern + @")\b(?::\d+(?::\d+)?)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static readonly RoutedEvent FileLinkClickedEvent = EventManager.RegisterRoutedEvent(
        nameof(FileLinkClicked),
        RoutingStrategy.Bubble,
        typeof(RoutedEventHandler),
        typeof(ChatTextBlock));

    public static readonly RoutedEvent CodePreviewRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(CodePreviewRequested),
        RoutingStrategy.Bubble,
        typeof(RoutedEventHandler),
        typeof(ChatTextBlock));

    public static readonly DependencyProperty FormattedContentProperty = DependencyProperty.Register(
        nameof(FormattedContent),
        typeof(string),
        typeof(ChatTextBlock),
        new PropertyMetadata(string.Empty, OnFormattedContentChanged));

    public static readonly DependencyProperty LineHeightProperty = DependencyProperty.Register(
        nameof(LineHeight),
        typeof(double),
        typeof(ChatTextBlock),
        new PropertyMetadata(double.NaN, OnVisualPropertyChanged));

    /// <summary>
    /// Canonical language id (for example "csharp", "xml", "json", "diff"). When non-empty the whole block renders
    /// as code instead of chat prose; empty means ordinary chat prose with optional fenced code blocks.
    /// </summary>
    public static readonly DependencyProperty CodeLanguageProperty = DependencyProperty.Register(
        nameof(CodeLanguage),
        typeof(string),
        typeof(ChatTextBlock),
        new PropertyMetadata(string.Empty, OnCodePropertyChanged));

    /// <summary>
    /// When true with <see cref="CodeLanguage"/>, the content is parsed as read_file output: the "File: ..." line
    /// and "N|" line-number gutters are dimmed and the remaining source is highlighted.
    /// </summary>
    public static readonly DependencyProperty ReadFileOutputProperty = DependencyProperty.Register(
        nameof(ReadFileOutput),
        typeof(bool),
        typeof(ChatTextBlock),
        new PropertyMetadata(false, OnCodePropertyChanged));

    private const double MaximumCodeBlockHeight = 420;
    // Streaming appends text many times per second; re-parsing and rebuilding the whole FlowDocument on every
    // change makes long answers quadratic and blocks the producer. Render at most once per interval instead.
    private static readonly TimeSpan RenderThrottleInterval = TimeSpan.FromMilliseconds(66);

    private bool _ready;
    private bool _rendering;
    private readonly DispatcherTimer _renderTimer;
    private string? _pendingContent;
    private readonly List<Hyperlink> _fileLinks = new();
    private DateTime _lastFileLinkActivation;
    private Hyperlink? _pressedFileLink;
    private Point? _fileLinkMouseDown;

    public ChatTextBlock()
    {
        IsReadOnly = true;
        IsDocumentEnabled = true;
        BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        Padding = new Thickness(0);
        FocusVisualStyle = null;
        Cursor = Cursors.IBeam;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalAlignment = VerticalAlignment.Top;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        SelectionOpacity = 0.35;
        SetResourceReference(SelectionBrushProperty, "AccentBrush");

        ContextMenu = BuildContextMenu();
        PreviewMouseWheel += OnPreviewMouseWheel;

        _renderTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = RenderThrottleInterval,
        };
        _renderTimer.Tick += OnRenderTimerTick;

        _ready = true;
        Render(string.Empty);
    }

    /// <summary>Raised when the user clicks a file path in prose; the preview panel should open that target.</summary>
    public event RoutedEventHandler? FileLinkClicked
    {
        add => AddHandler(FileLinkClickedEvent, value);
        remove => RemoveHandler(FileLinkClickedEvent, value);
    }

    /// <summary>Raised when the user asks to open a fenced code block in the side preview panel.</summary>
    public event RoutedEventHandler? CodePreviewRequested
    {
        add => AddHandler(CodePreviewRequestedEvent, value);
        remove => RemoveHandler(CodePreviewRequestedEvent, value);
    }

    public string FormattedContent
    {
        get => (string)GetValue(FormattedContentProperty);
        set => SetValue(FormattedContentProperty, value);
    }

    /// <summary>Line height in device-independent pixels; NaN uses the font's natural line height.</summary>
    public double LineHeight
    {
        get => (double)GetValue(LineHeightProperty);
        set => SetValue(LineHeightProperty, value);
    }

    public string CodeLanguage
    {
        get => (string)GetValue(CodeLanguageProperty);
        set => SetValue(CodeLanguageProperty, value);
    }

    public bool ReadFileOutput
    {
        get => (bool)GetValue(ReadFileOutputProperty);
        set => SetValue(ReadFileOutputProperty, value);
    }

    private static void OnFormattedContentChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        ((ChatTextBlock)sender).ScheduleRender((string?)args.NewValue ?? string.Empty);
    }

    private static void OnVisualPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var block = (ChatTextBlock)sender;
        if (block._ready)
        {
            block.RenderCurrent();
        }
    }

    private static void OnCodePropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var block = (ChatTextBlock)sender;
        if (block._ready)
        {
            block.RenderCurrent();
        }
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (!_ready || _rendering)
        {
            return;
        }

        if (e.Property == ForegroundProperty
            || e.Property == FontFamilyProperty
            || e.Property == FontSizeProperty
            || e.Property == FontWeightProperty
            || e.Property == FontStyleProperty)
        {
            RenderCurrent();
        }
    }

    private void ScheduleRender(string content)
    {
        _pendingContent = content;
        if (!_renderTimer.IsEnabled)
        {
            _renderTimer.Start();
        }
    }

    private void OnRenderTimerTick(object? sender, EventArgs e)
    {
        _renderTimer.Stop();
        FlushPendingRender();
    }

    private void FlushPendingRender()
    {
        if (_pendingContent is not { } content)
        {
            return;
        }

        _pendingContent = null;
        Render(content);
    }

    /// <summary>Immediately re-renders with the latest content, superseding any throttled pending render.</summary>
    private void RenderCurrent()
    {
        _renderTimer.Stop();
        _pendingContent = null;
        Render(FormattedContent);
    }

    private void Render(string content)
    {
        _rendering = true;
        _fileLinks.Clear();
        try
        {
            var document = new FlowDocument
            {
                PagePadding = new Thickness(0),
                Foreground = Foreground,
                FontFamily = FontFamily,
                FontSize = FontSize,
                FontWeight = FontWeight,
                FontStyle = FontStyle,
                TextAlignment = TextAlignment.Left,
            };

            if (!string.IsNullOrEmpty(content))
            {
                if (!string.IsNullOrEmpty(CodeLanguage))
                {
                    // Code mode: the whole block is one tool-output or source preview.
                    var paragraph = CreateParagraph(LineHeight);
                    paragraph.FlowDirection = FlowDirection.LeftToRight;
                    AddCodeInlines(paragraph.Inlines, content, CodeLanguage, ReadFileOutput);
                    document.Blocks.Add(paragraph);
                }
                else
                {
                    foreach (var segment in CodeFence.Split(content))
                    {
                        if (segment.IsCode)
                        {
                            var card = new BlockUIContainer(CreateCodeBlockCard(segment.Text, segment.Language))
                            {
                                Margin = new Thickness(0),
                            };
                            document.Blocks.Add(card);
                        }
                        else if (segment.Text.Length > 0)
                        {
                            NativeMarkdownFlowRenderer.AppendMarkdownBlocks(
                                document.Blocks,
                                segment.Text,
                                LineHeight,
                                Foreground,
                                AddPathOrCodeInline);
                        }
                    }
                }
            }

            Document = document;
        }
        finally
        {
            _rendering = false;
        }
    }

    private static Paragraph CreateParagraph(double lineHeight)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0) };
        if (!double.IsNaN(lineHeight) && lineHeight > 0)
        {
            paragraph.LineHeight = lineHeight;
        }

        return paragraph;
    }

    /// <summary>Builds the Codex-style fenced code card: language header with Copy / Open preview, then no-wrap code.</summary>
    private Border CreateCodeBlockCard(string code, string language)
    {
        var normalizedLanguage = SyntaxHighlighter.NormalizeLanguage(language);
        var normalizedCode = code.Replace("\r\n", "\n").Replace('\r', '\n');
        var displayName = SyntaxHighlighter.DisplayName(
            string.IsNullOrWhiteSpace(language) ? normalizedLanguage : language);

        var languageLabel = new TextBlock
        {
            Text = displayName.ToUpperInvariant(),
            FontFamily = CodeTheme.MonoFontFamily,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = CodeTheme.Header,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };

        var copyButton = CreateCodeBlockButton("Copy", "Copy code block");
        copyButton.Click += (_, _) =>
        {
            if (TrySetClipboard(normalizedCode))
            {
                FlashLabel(copyButton, "Copy", "Copied");
            }
        };

        var previewButton = CreateCodeBlockButton("Open preview", "Open this code block in the side preview panel");
        previewButton.Click += (_, _) => RaiseEvent(new CodePreviewRequestedEventArgs(
            new CodePreviewRequest(normalizedLanguage, normalizedCode, $"{displayName} snippet"))
        {
            RoutedEvent = CodePreviewRequestedEvent,
            Source = this,
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        actions.Children.Add(copyButton);
        actions.Children.Add(previewButton);

        var header = new Grid
        {
            Background = CodeTheme.HeaderBackground,
            Height = 30,
        };
        header.Children.Add(languageLabel);
        header.Children.Add(actions);

        var codeText = new TextBlock
        {
            FontFamily = CodeTheme.MonoFontFamily,
            FontSize = 14,
            LineHeight = 22,
            Foreground = CodeTheme.Plain,
            TextWrapping = TextWrapping.NoWrap,
            TextAlignment = TextAlignment.Left,
            FlowDirection = FlowDirection.LeftToRight,
        };
        AddCodeInlines(codeText.Inlines, normalizedCode, normalizedLanguage, readFileOutput: false);

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = MaximumCodeBlockHeight,
            Focusable = false,
            Content = new Border
            {
                Padding = new Thickness(12, 9, 12, 10),
                Child = codeText,
            },
        };
        scroller.PreviewMouseWheel += OnNestedPreviewMouseWheel;

        var body = new StackPanel();
        body.Children.Add(header);
        body.Children.Add(scroller);

        return new Border
        {
            Background = CodeTheme.Background,
            BorderBrush = CodeTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 6, 0, 8),
            ClipToBounds = true,
            Child = body,
            FlowDirection = FlowDirection.LeftToRight,
            Tag = new CodeBlockTag(normalizedCode, normalizedLanguage),
        };
    }

    private static Button CreateCodeBlockButton(string content, string tooltip)
    {
        var button = new Button
        {
            Content = content,
            ToolTip = tooltip,
            Focusable = false,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "CodeBlockButtonStyle");
        return button;
    }

    private static void AddCodeInlines(InlineCollection target, string code, string language, bool readFileOutput)
    {
        var tokens = readFileOutput
            ? SyntaxHighlighter.TokenizeToolOutput(code, language, readFileOutput: true)
            : SyntaxHighlighter.Tokenize(code, language);
        foreach (var token in tokens)
        {
            var parts = token.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (var index = 0; index < parts.Length; index++)
            {
                if (index > 0)
                {
                    target.Add(new LineBreak());
                }

                if (parts[index].Length == 0)
                {
                    continue;
                }

                var run = new Run(parts[index]);
                CodeTheme.StyleRun(run, token.Kind);
                target.Add(run);
            }
        }
    }

    private void FillParagraph(Paragraph paragraph, string content)
    {
        var offset = 0;
        foreach (Match match in Tokens.Matches(content))
        {
            if (match.Index > offset)
            {
                paragraph.Inlines.Add(new Run(content[offset..match.Index]));
            }

            if (match.Groups["bold"].Success)
            {
                var value = match.Groups["bold"].Value;
                paragraph.Inlines.Add(new Bold(new Run(value[2..^2])));
            }
            else
            {
                AddPathOrCodeInline(paragraph.Inlines, match.Groups["path"].Value);
            }

            offset = match.Index + match.Length;
        }

        if (offset < content.Length)
        {
            paragraph.Inlines.Add(new Run(content[offset..]));
        }
    }

    private void AddPathOrCodeInline(InlineCollection target, string value)
    {
        var isBackticked = value.Length >= 2 && value[0] == '`' && value[^1] == '`';
        if (FileReference.TryParse(value, out var reference, out var trailing)
            && FileReference.LooksLikePath(reference.Path))
        {
            var link = new Hyperlink(new Run(reference.DisplayTarget))
            {
                Foreground = CodeTheme.PathForeground,
                Background = CodeTheme.PathBackground,
                TextDecorations = TextDecorations.Underline,
                ToolTip = $"Preview {reference.DisplayTarget} in the side panel",
                Cursor = Cursors.Hand,
                Tag = reference,
            };
            link.Click += (_, _) => ActivateFileLink(reference);
            target.Add(link);
            _fileLinks.Add(link);
            if (trailing.Length > 0)
            {
                target.Add(new Run(trailing));
            }

            return;
        }

        if (isBackticked)
        {
            var fontSize = double.IsNaN(FontSize) || FontSize <= 0 ? 14 : Math.Max(12, Math.Round(FontSize * 0.9));
            target.Add(new Run(value[1..^1])
            {
                FontFamily = CodeTheme.MonoFontFamily,
                FontSize = fontSize,
                Foreground = CodeTheme.InlineCodeForeground,
                Background = CodeTheme.InlineCodeBackground,
            });
            return;
        }

        target.Add(new Run(value));
    }

    /// <summary>
    /// A read-only RichTextBox only delivers hyperlink clicks once it holds keyboard focus, which makes the first
    /// click on a path in an unfocused message just focus the block. Remember the press and activate the link on
    /// release so a single click always opens the preview.
    /// </summary>
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var link = FindHyperlink(e.GetPosition(this));
        _pressedFileLink = link;
        _fileLinkMouseDown = link is not null ? PointToScreen(e.GetPosition(this)) : null;
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var downPoint = _fileLinkMouseDown;
        var link = _pressedFileLink;
        _fileLinkMouseDown = null;
        _pressedFileLink = null;
        if (!e.Handled && downPoint is { } start && link?.Tag is FileReference reference)
        {
            var end = PointToScreen(e.GetPosition(this));
            if (Math.Abs(end.X - start.X) <= 5 && Math.Abs(end.Y - start.Y) <= 5)
            {
                ActivateFileLink(reference);
            }
        }

        base.OnMouseLeftButtonUp(e);
    }

    private void ActivateFileLink(FileReference reference)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastFileLinkActivation).TotalMilliseconds < 250)
        {
            return;
        }

        _lastFileLinkActivation = now;
        RaiseEvent(new FileLinkClickedEventArgs(reference)
        {
            RoutedEvent = FileLinkClickedEvent,
            Source = this,
        });
    }

    private Hyperlink? FindHyperlink(Point point)
    {
        var position = GetPositionFromPoint(point, true);
        if (position is null)
        {
            return null;
        }

        foreach (var link in _fileLinks)
        {
            if (position.CompareTo(link.ContentStart) >= 0 && position.CompareTo(link.ContentEnd) <= 0)
            {
                return link;
            }
        }

        return null;
    }

    private ContextMenu BuildContextMenu()
    {
        var copy = CreateMenuItem("Copy", ApplicationCommands.Copy);
        copy.CommandTarget = this;

        var copyMessage = CreateMenuItem("Copy message");
        copyMessage.Click += (_, _) => CopyWholeMessage();

        var selectAll = CreateMenuItem("Select all", ApplicationCommands.SelectAll);
        selectAll.CommandTarget = this;

        var menu = new ContextMenu { Items = { copy, copyMessage, selectAll } };
        menu.SetResourceReference(StyleProperty, "ChatContextMenuStyle");
        return menu;
    }

    private static MenuItem CreateMenuItem(string header, ICommand? command = null)
    {
        var item = command is null
            ? new MenuItem { Header = header }
            : new MenuItem { Header = header, Command = command };
        item.SetResourceReference(StyleProperty, "ChatMenuItemStyle");
        return item;
    }

    private void CopyWholeMessage()
    {
        var text = ExtractMessageText();
        if (text.Length == 0)
        {
            return;
        }

        TrySetClipboard(text);
    }

    /// <summary>Copies prose and code cards in document order so BlockUIContainer code blocks are not lost.</summary>
    private string ExtractMessageText()
    {
        var builder = new StringBuilder();
        foreach (var block in Document.Blocks)
        {
            if (block is BlockUIContainer { Tag: CodeBlockTag tag })
            {
                builder.Append(tag.Code).Append('\n').Append('\n');
                continue;
            }

            var range = new TextRange(block.ContentStart, block.ContentEnd);
            var text = range.Text.TrimEnd('\r', '\n');
            if (text.Length == 0)
            {
                continue;
            }

            builder.Append(text).Append('\n').Append('\n');
        }

        if (builder.Length == 0)
        {
            var fallback = new TextRange(Document.ContentStart, Document.ContentEnd);
            return fallback.Text.TrimEnd('\r', '\n');
        }

        return builder.ToString().TrimEnd('\r', '\n');
    }

    private static bool TrySetClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (ExternalException)
        {
            // Another application can hold the clipboard briefly; retrying on the next click is enough.
            return false;
        }
    }

    private static void FlashLabel(Button button, string original, string temporary)
    {
        button.Content = temporary;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            button.Content = original;
        };
        timer.Start();
    }

    /// <summary>
    /// RichTextBox handles the mouse wheel even when scrolling is disabled, which would stop the surrounding chat
    /// list from scrolling while the pointer is over a message. Forward the wheel to the visual parent instead.
    /// </summary>
    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ForwardWheel(this, e);
    }

    private void OnNestedPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer { ScrollableHeight: > 0.5 })
        {
            return;
        }

        ForwardWheel((DependencyObject)sender, e);
    }

    private static void ForwardWheel(DependencyObject source, MouseWheelEventArgs e)
    {
        if (e.Handled || VisualTreeHelper.GetParent(source) is not UIElement parent)
        {
            return;
        }

        e.Handled = true;
        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = source,
        });
    }

    private sealed record CodeBlockTag(string Code, string Language);
}

/// <summary>Request to show a code snippet in the side preview panel.</summary>
public sealed record CodePreviewRequest(string Language, string Code, string? Title = null);

public sealed class FileLinkClickedEventArgs : RoutedEventArgs
{
    public FileLinkClickedEventArgs(FileReference reference) => Reference = reference;

    public FileReference Reference { get; }
}

public sealed class CodePreviewRequestedEventArgs : RoutedEventArgs
{
    public CodePreviewRequestedEventArgs(CodePreviewRequest request) => Request = request;

    public CodePreviewRequest Request { get; }
}
