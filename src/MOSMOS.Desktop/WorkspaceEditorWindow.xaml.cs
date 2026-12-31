using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Text;
using MOSMOS.Tools.Editing;
using Microsoft.Win32;

namespace MOSMOS.Desktop;

public partial class WorkspaceEditorWindow : Window
{
    private readonly WorkspaceEditingService _editing;
    private readonly UnsavedBufferRegistry _buffers;
    private readonly string _root;
    private bool _busy;
    private string? _pendingPath;
    private int? _pendingLine;

    public WorkspaceEditorWindow(
        WorkspaceEditingService editing,
        UnsavedBufferRegistry buffers,
        string root,
        string? initialPath = null,
        int? initialLine = null)
    {
        _editing = editing;
        _buffers = buffers;
        _root = root;
        _pendingPath = initialPath;
        _pendingLine = initialLine;
        InitializeComponent();
        Title = $"Workspace source editor · {root}";
        StatusText.Text = "Enter a workspace-relative file path to open a document.";
        if (!string.IsNullOrWhiteSpace(initialPath))
        {
            PathInput.Text = initialPath;
        }

        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        SourceInitialized += (_, _) => WindowFrame.ApplyRoundedCorners(this, 8);
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    public string Root => _root;

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        var path = _pendingPath;
        var line = _pendingLine;
        _pendingPath = null;
        _pendingLine = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            await OpenFileAsync(path, line);
        }
        else
        {
            PathInput.Focus();
        }
    }

    /// <summary>Opens a workspace-relative file in this editor window and optionally moves the caret to a 1-based line.</summary>
    public async Task OpenFileAsync(string path, int? line = null)
    {
        if (_busy || string.IsNullOrWhiteSpace(path))
        {
            _pendingPath = path;
            _pendingLine = line;
            return;
        }

        PathInput.Text = path;
        await OpenAsync(line);
    }

    private async void OpenClicked(object sender, RoutedEventArgs e) => await OpenAsync();

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            SaveClicked(sender, new RoutedEventArgs());
        }
    }

    private async void BrowseClicked(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Open workspace document",
            InitialDirectory = _root,
            CheckFileExists = true,
            Multiselect = false,
            Filter = "All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true)
        {
            PathInput.Text = Path.GetRelativePath(_root, dialog.FileName);
            await OpenAsync();
        }
    }

    private async void PathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await OpenAsync();
        }
    }

    private async Task OpenAsync(int? line = null)
    {
        if (_busy || string.IsNullOrWhiteSpace(PathInput.Text))
        {
            return;
        }

        SetBusy(true);
        try
        {
            var result = await _editing.LoadEditorFileAsync(_root, PathInput.Text.Trim());
            if (!result.Success)
            {
                StatusText.Text = result.ErrorMessage;
                return;
            }

            foreach (TabItem tab in Documents.Items)
            {
                if (tab.Tag is DocumentView document &&
                    string.Equals(document.FullPath, result.FullPath, StringComparison.OrdinalIgnoreCase))
                {
                    Documents.SelectedItem = tab;
                    if (line is > 0)
                    {
                        document.NavigateToLine(line.Value);
                    }

                    StatusText.Text = $"Selected {result.RelativePath}";
                    return;
                }
            }

            var view = new DocumentView(result, _root, _buffers);
            var item = new TabItem { Content = view, Tag = view, Header = result.RelativePath + (view.IsDirty ? " *" : "") };
            view.DirtyChanged += (_, _) => item.Header = result.RelativePath + (view.IsDirty ? " *" : "");
            Documents.Items.Add(item);
            Documents.SelectedItem = item;
            if (line is > 0)
            {
                view.NavigateToLine(line.Value);
            }

            StatusText.Text = result.Exists ? $"Opened {result.RelativePath}" : $"New document: {result.RelativePath}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open document: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }

        var pendingPath = _pendingPath;
        var pendingLine = _pendingLine;
        _pendingPath = null;
        _pendingLine = null;
        if (!string.IsNullOrWhiteSpace(pendingPath))
        {
            await OpenFileAsync(pendingPath, pendingLine);
        }
    }

    private async void SaveClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || Documents.SelectedItem is not TabItem { Tag: DocumentView document })
        {
            return;
        }

        SetBusy(true);
        try
        {
            var result = await _editing.SaveEditorAsync(_root, document.RelativePath, document.ContentText,
                document.BaseSha256, taskId: null);
            if (result.Success)
            {
                document.MarkSaved(result.Sha256);
                StatusText.Text = $"Saved {document.RelativePath}. See Change history for the diff.";
            }
            else
            {
                StatusText.Text = $"Save failed: {result.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not save document: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void CloseTabClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || Documents.SelectedItem is not TabItem { Tag: DocumentView document } tab)
        {
            return;
        }

        if (document.IsDirty && MessageBox.Show(this, $"Discard unsaved edits to {document.RelativePath}?",
                "Close document", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        document.Release();
        Documents.Items.Remove(tab);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            return;
        }

        var documents = Documents.Items.Cast<TabItem>().Select(tab => (DocumentView)tab.Tag).ToArray();
        if (documents.Any(document => document.IsDirty) &&
            MessageBox.Show(this, "Discard unsaved edits in all open documents?", "Close editor",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        foreach (var document in documents)
        {
            document.Release();
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        IsEnabled = !busy;
    }

    private sealed class DocumentView : Grid
    {
        private static readonly FontFamily MonoFamily = CodeTheme.MonoFontFamily;
        private static readonly Brush EditorBackground = CodeTheme.EditorBackground;
        private static readonly Brush ToolbarBackground = CodeTheme.EditorToolbarBackground;
        private static readonly Brush GutterBackground = CodeTheme.EditorGutterBackground;
        private static readonly Brush GutterForeground = CodeTheme.Gutter;
        private static readonly Brush EditorForeground = CodeTheme.EditorForeground;
        private static readonly Brush Border = CodeTheme.Border;
        private static readonly Brush SecondaryForeground = CodeTheme.Plain;
        private static readonly Brush MutedForeground = CodeTheme.Comment;
        private static readonly Brush Accent = CodeTheme.Accent;
        private static readonly Brush Selection = CodeTheme.Selection;
        private static readonly Brush KeywordForeground = CodeTheme.Keyword;
        private static readonly Brush StringForeground = CodeTheme.String;
        private static readonly Brush CommentForeground = CodeTheme.Comment;
        private static readonly Brush NumberForeground = CodeTheme.Number;
        private static readonly Brush TypeForeground = CodeTheme.Type;
        private static readonly Brush FunctionForeground = CodeTheme.Function;
        private static readonly Brush MemberForeground = CodeTheme.Member;
        private static readonly Brush DiffAddedForeground = CodeTheme.DiffAdded;
        private static readonly Brush DiffRemovedForeground = CodeTheme.DiffRemoved;
        private static readonly Brush DiffHeaderForeground = CodeTheme.DiffHeader;
        private static readonly Brush HeaderForeground = CodeTheme.Header;

        private readonly string _root;
        private readonly UnsavedBufferRegistry _buffers;
        private readonly TextBox _editor;
        private readonly TextBox _numbers;
        private readonly RichTextBox _preview;
        private readonly Button _previewButton;
        private readonly TextBlock _position;
        private string _savedText;
        private bool _exists;
        private bool _previewVisible;
        private int? _pendingLine;

        public DocumentView(EditorFileLoadResult result, string root, UnsavedBufferRegistry buffers)
        {
            _root = root;
            _buffers = buffers;
            RelativePath = result.RelativePath;
            FullPath = result.FullPath;
            BaseSha256 = result.Sha256;
            _savedText = result.Content;
            _exists = result.Exists;
            Background = EditorBackground;

            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var toolbar = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            _previewButton = new Button { Content = "Syntax preview" };
            _previewButton.SetResourceReference(StyleProperty, "ChipButtonStyle");
            _previewButton.Click += (_, _) => TogglePreview();
            DockPanel.SetDock(_previewButton, Dock.Right);
            toolbar.Children.Add(_previewButton);
            _position = new TextBlock
            {
                Text = "Ln 1, Col 1", Margin = new Thickness(12, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center, FontFamily = MonoFamily,
                FontSize = 11.5, Foreground = MutedForeground
            };
            DockPanel.SetDock(_position, Dock.Right);
            toolbar.Children.Add(_position);
            toolbar.Children.Add(new TextBlock
            {
                Text = $"{RelativePath} · {result.EncodingName}", VerticalAlignment = VerticalAlignment.Center,
                FontFamily = MonoFamily, FontSize = 12.5, Foreground = SecondaryForeground,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Children.Add(new Border
            {
                Background = ToolbarBackground, BorderBrush = Border,
                BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12, 6, 10, 6),
                Child = toolbar
            });

            var body = new Grid();
            SetRow(body, 1);
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _numbers = MakeTextBox();
            _numbers.IsReadOnly = true;
            _numbers.Focusable = false;
            _numbers.Background = Brushes.Transparent;
            _numbers.Foreground = GutterForeground;
            _numbers.Padding = new Thickness(6, 6, 8, 6);
            _numbers.TextAlignment = TextAlignment.Right;
            _numbers.PreviewMouseWheel += (_, e) => e.Handled = true;
            _numbers.Loaded += (_, _) =>
            {
                _numbers.ApplyTemplate();
                if (_numbers.Template.FindName("PART_ContentHost", _numbers) is ScrollViewer viewer)
                {
                    viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
                    viewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
                }
            };
            body.Children.Add(new Border
            {
                Background = GutterBackground, BorderBrush = Border,
                BorderThickness = new Thickness(0, 0, 1, 0), Child = _numbers
            });
            _editor = MakeTextBox();
            _editor.AcceptsReturn = true;
            _editor.AcceptsTab = true;
            _editor.IsUndoEnabled = true;
            _editor.Text = result.Content;
            _editor.TextChanged += (_, _) => OnTextChanged();
            _editor.SelectionChanged += (_, _) => UpdatePosition();
            _editor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, args) =>
            {
                if (args.VerticalChange != 0)
                {
                    _numbers.ScrollToVerticalOffset(args.VerticalOffset);
                }
            }));
            SetColumn(_editor, 1);
            body.Children.Add(_editor);
            _preview = new RichTextBox
            {
                IsReadOnly = true, Visibility = Visibility.Collapsed, FontFamily = MonoFamily, FontSize = 14.5,
                Background = EditorBackground, Foreground = EditorForeground, BorderThickness = new Thickness(0),
                Padding = new Thickness(12, 9, 12, 9), SelectionBrush = Selection,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            SetColumn(_preview, 1);
            body.Children.Add(_preview);
            Children.Add(body);
            UpdateNumbers();
            Loaded += (_, _) => UpdateNumbers();
        }

        public string RelativePath { get; }
        public string FullPath { get; }
        public string? BaseSha256 { get; private set; }
        public string ContentText => _editor.Text;
        public bool IsDirty => !_exists || !string.Equals(_savedText, _editor.Text, StringComparison.Ordinal);
        public event EventHandler? DirtyChanged;

        public void MarkSaved(string? hash)
        {
            BaseSha256 = hash;
            _savedText = _editor.Text;
            _exists = true;
            Release();
            DirtyChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Release() => _buffers.Remove(_root, FullPath);

        public void NavigateToLine(int lineNumber)
        {
            _pendingLine = Math.Max(1, lineNumber);
            if (IsLoaded)
            {
                ApplyNavigation();
            }
            else
            {
                Loaded += (_, _) => ApplyNavigation();
            }
        }

        private void ApplyNavigation()
        {
            if (_pendingLine is not { } requested)
            {
                return;
            }

            _pendingLine = null;
            _editor.UpdateLayout();
            var lastLine = Math.Max(0, _editor.LineCount - 1);
            var index = Math.Clamp(requested - 1, 0, lastLine);
            var charIndex = _editor.GetCharacterIndexFromLineIndex(index);
            if (charIndex < 0)
            {
                charIndex = 0;
            }

            _editor.Focus();
            _editor.CaretIndex = Math.Min(charIndex, _editor.Text.Length);
            _editor.Select(_editor.CaretIndex, 0);
            _editor.ScrollToLine(index);
            UpdatePosition();
        }

        private void OnTextChanged()
        {
            if (IsDirty)
            {
                _buffers.Set(_root, FullPath, _editor.Text);
            }
            else
            {
                Release();
            }
            UpdateNumbers();
            DirtyChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateNumbers()
        {
            var count = _editor.LineCount;
            var text = new StringBuilder();
            for (var i = 1; i <= count; i++)
            {
                if (i > 1) text.Append('\n');
                text.Append(i);
            }
            _numbers.Text = text.ToString();
        }

        private void UpdatePosition()
        {
            var caret = _editor.CaretIndex;
            var line = Math.Max(0, _editor.GetLineIndexFromCharacterIndex(caret));
            var start = Math.Max(0, _editor.GetCharacterIndexFromLineIndex(line));
            _position.Text = $"Ln {line + 1}, Col {caret - start + 1}";
        }

        private void TogglePreview()
        {
            _previewVisible = !_previewVisible;
            if (_previewVisible)
            {
                _preview.Document = Highlight(_editor.Text, SyntaxHighlighter.LanguageFromPath(RelativePath));
            }
            _editor.Visibility = _previewVisible ? Visibility.Collapsed : Visibility.Visible;
            _preview.Visibility = _previewVisible ? Visibility.Visible : Visibility.Collapsed;
            _previewButton.Content = _previewVisible ? "Edit source" : "Syntax preview";
        }

        private static TextBox MakeTextBox() => new()
        {
            FontFamily = MonoFamily, FontSize = 14.5, TextWrapping = TextWrapping.NoWrap,
            Background = EditorBackground, Foreground = EditorForeground, BorderThickness = new Thickness(0),
            CaretBrush = Accent, SelectionBrush = Selection, FocusVisualStyle = null,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10, 6, 10, 6),
            FlowDirection = FlowDirection.LeftToRight
        };

        private static FlowDocument Highlight(string source, string language)
        {
            var paragraph = new Paragraph
            {
                Margin = new Thickness(0),
                FontFamily = MonoFamily,
                FontSize = 14.5,
                LineHeight = 22
            };
            foreach (var token in SyntaxHighlighter.Tokenize(source, language))
            {
                var parts = token.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                for (var index = 0; index < parts.Length; index++)
                {
                    if (index > 0)
                    {
                        paragraph.Inlines.Add(new LineBreak());
                    }

                    if (parts[index].Length == 0)
                    {
                        continue;
                    }

                    var run = new Run(parts[index]) { Foreground = BrushFor(token.Kind) };
                    if (token.Kind == CodeTokenKind.Comment)
                    {
                        run.FontStyle = FontStyles.Italic;
                    }
                    else if (token.Kind is CodeTokenKind.Header or CodeTokenKind.Keyword or CodeTokenKind.Tag
                        or CodeTokenKind.Type or CodeTokenKind.DiffAdded or CodeTokenKind.DiffHeader or CodeTokenKind.Function)
                    {
                        run.FontWeight = FontWeights.SemiBold;
                    }
                    else if (token.Kind == CodeTokenKind.DiffRemoved)
                    {
                        run.FontStyle = FontStyles.Italic;
                    }

                    paragraph.Inlines.Add(run);
                }
            }

            return new FlowDocument(paragraph) { PagePadding = new Thickness(0) };
        }

        private static Brush BrushFor(CodeTokenKind kind) => kind switch
        {
            CodeTokenKind.Keyword or CodeTokenKind.Tag => KeywordForeground,
            CodeTokenKind.String => StringForeground,
            CodeTokenKind.Comment => CommentForeground,
            CodeTokenKind.Number => NumberForeground,
            CodeTokenKind.Type => TypeForeground,
            CodeTokenKind.Function => FunctionForeground,
            CodeTokenKind.Attribute or CodeTokenKind.Property => MemberForeground,
            CodeTokenKind.DiffAdded => DiffAddedForeground,
            CodeTokenKind.DiffRemoved => DiffRemovedForeground,
            CodeTokenKind.DiffHeader => DiffHeaderForeground,
            CodeTokenKind.Gutter => GutterForeground,
            CodeTokenKind.Header => HeaderForeground,
            _ => EditorForeground,
        };
    }

    private void MinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeClicked(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
