using System.Diagnostics;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MOSMOS.Core.Localization;
using MOSMOS.Desktop.Services;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Tools.Editing;

namespace MOSMOS.Desktop;

/// <summary>
/// Built-in browser side-panel view for previewing local HTML pages and browsing the web. Local files are served
/// through a virtual HTTPS host mapped to the workspace (or the file's folder) so relative assets, modules and fetch
/// work like a normal site while cross-origin access to those files stays denied.
/// </summary>
public partial class BrowserPanelView : UserControl
{
    private const string PreviewHost = "preview.mosmos.example";

    public static readonly DependencyProperty WorkspaceRootProperty = DependencyProperty.Register(
        nameof(WorkspaceRoot),
        typeof(string),
        typeof(BrowserPanelView),
        new PropertyMetadata(null));

    private MOSMOSPaths? _paths;
    private ILogger<BrowserPanelView> _logger = NullLogger<BrowserPanelView>.Instance;
    private string _userDataFolder = string.Empty;
    private string _startPageHtml = string.Empty;
    private CoreWebView2? _core;
    private string? _pendingTarget;
    private string? _localMapRoot;
    private Uri? _lastSystemUri;
    private bool _initialized;
    private bool _initializing;
    private bool _initFailed;
    private bool _closed;

    public BrowserPanelView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        IsVisibleChanged += OnIsVisibleChanged;
        Unloaded += OnUnloaded;
        UpdateAddressPlaceholder();
        UpdateNavigationState();
    }

    /// <summary>Workspace used to resolve relative file paths typed in the address bar.</summary>
    public string? WorkspaceRoot
    {
        get => (string?)GetValue(WorkspaceRootProperty);
        set => SetValue(WorkspaceRootProperty, value);
    }

    /// <summary>Provides the profile folder and logger; called once by the main window after construction.</summary>
    public void Initialize(MOSMOSPaths paths, ILogger<BrowserPanelView> logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _userDataFolder = Path.Combine(_paths.RootDirectory, "browser");
        _startPageHtml = BuildStartPageHtml();
    }

    /// <summary>Opens a URL, an absolute or workspace-relative file path, or a search query.</summary>
    public void OpenTarget(string? target)
    {
        var trimmed = target?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return;
        }

        _pendingTarget = trimmed;
        if (_initialized && _core is not null)
        {
            _pendingTarget = null;
            NavigateInput(trimmed);
        }
        else if (_initFailed)
        {
            TryResolvePendingSystemUri();
        }
    }

    /// <summary>Moves keyboard focus to the address bar, selecting its contents.</summary>
    public void FocusAddress()
    {
        AddressBox.Focus();
        AddressBox.SelectAll();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (IsVisible)
        {
            await InitializeAsync();
        }
    }

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            await InitializeAsync();
        }
    }

    private async Task InitializeAsync()
    {
        if (_initialized || _initializing || _closed || _paths is null)
        {
            return;
        }

        _initializing = true;
        try
        {
            Directory.CreateDirectory(_userDataFolder);
            var environment = await CoreWebView2Environment.CreateAsync(null, _userDataFolder);
            if (_closed)
            {
                return;
            }

            await Web.EnsureCoreWebView2Async(environment);
            if (_closed)
            {
                return;
            }

            var core = Web.CoreWebView2;
            if (core is null)
            {
                ShowInitError(GetText("Loc.Browser.InitError"), GetText("Loc.Browser.InitErrorDetail"));
                return;
            }

            _core = core;
            _core.Settings.AreDefaultContextMenusEnabled = true;
            _core.Settings.AreDevToolsEnabled = true;
            _core.Settings.IsStatusBarEnabled = false;
            _core.Settings.IsZoomControlEnabled = true;
            _core.Settings.IsBuiltInErrorPageEnabled = true;

            _core.NavigationStarting += OnNavigationStarting;
            _core.SourceChanged += OnSourceChanged;
            _core.NavigationCompleted += OnNavigationCompleted;
            _core.HistoryChanged += OnHistoryChanged;
            _core.NewWindowRequested += OnNewWindowRequested;
            _core.StatusBarTextChanged += OnStatusBarTextChanged;
            _core.DownloadStarting += OnDownloadStarting;
            _core.ProcessFailed += OnProcessFailed;

            _initialized = true;
            InitOverlay.Visibility = Visibility.Collapsed;
            ErrorOverlay.Visibility = Visibility.Collapsed;
            Web.Visibility = Visibility.Visible;

            if (_pendingTarget is { Length: > 0 } target)
            {
                _pendingTarget = null;
                NavigateInput(target);
            }
            else
            {
                ShowStartPage();
                AddressBox.Focus();
            }
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            _logger.LogWarning(ex, "The Microsoft Edge WebView2 Runtime is not installed.");
            if (!_closed)
            {
                ShowInitError(GetText("Loc.Browser.RuntimeMissing"), GetText("Loc.Browser.RuntimeMissingDetail"));
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _logger.LogError(ex, "Initializing the built-in browser failed.");
                ShowInitError(GetText("Loc.Browser.InitError"), GetText("Loc.Browser.InitErrorDetail"));
            }
        }
        finally
        {
            _initializing = false;
        }
    }

    private void ShowInitError(string title, string? detail)
    {
        _initFailed = true;
        InitOverlay.Visibility = Visibility.Collapsed;
        Web.Visibility = Visibility.Collapsed;
        ErrorOverlay.Visibility = Visibility.Visible;
        ErrorTitleText.Text = title;
        ErrorDetailText.Text = detail ?? string.Empty;
        ErrorDetailText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        SetStatus(title, isError: true);
        TryResolvePendingSystemUri();
    }

    private void TryResolvePendingSystemUri()
    {
        if (_pendingTarget is not { Length: > 0 } pending)
        {
            return;
        }

        if (BrowserAddressResolver.TryResolve(pending, WorkspaceRoot, out var target, out _))
        {
            _lastSystemUri = target.Uri;
        }
    }

    private void NavigateInput(string input)
    {
        if (_core is null)
        {
            _pendingTarget = input;
            if (_initFailed)
            {
                TryResolvePendingSystemUri();
            }

            return;
        }

        if (!BrowserAddressResolver.TryResolve(input, WorkspaceRoot, out var target, out var error))
        {
            SetStatus(error, isError: true);
            return;
        }

        NavigateToTarget(target);
    }

    private void NavigateToTarget(BrowserTarget target)
    {
        if (_core is null)
        {
            return;
        }

        _lastSystemUri = target.Uri;
        if (target.Kind == BrowserTargetKind.LocalFile && target.LocalFilePath is { Length: > 0 } file)
        {
            NavigateToLocalFile(file, target.Uri);
            return;
        }

        SetAddress(target.Address);
        _core.Navigate(target.Uri.AbsoluteUri);
    }

    private void NavigateToLocalFile(string filePath, Uri fileUri)
    {
        if (_core is null)
        {
            return;
        }

        var workspaceRoot = WorkspaceRoot;
        var root = !string.IsNullOrWhiteSpace(workspaceRoot) && ExternalAttachmentLoader.IsInsideWorkspace(workspaceRoot, filePath)
            ? Path.GetFullPath(workspaceRoot)
            : Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(root) || root.Length >= 260)
        {
            SetAddress(filePath);
            _core.Navigate(fileUri.AbsoluteUri);
            return;
        }

        try
        {
            if (!string.Equals(_localMapRoot, root, StringComparison.OrdinalIgnoreCase))
            {
                if (_localMapRoot is not null)
                {
                    _core.ClearVirtualHostNameToFolderMapping(PreviewHost);
                }

                _core.SetVirtualHostNameToFolderMapping(PreviewHost, root, CoreWebView2HostResourceAccessKind.Deny);
                _localMapRoot = root;
            }

            var relative = Path.GetRelativePath(root, filePath).Replace('\\', '/');
            var encoded = string.Join('/', relative.Split('/').Select(Uri.EscapeDataString));
            SetAddress(filePath);
            _core.Navigate($"https://{PreviewHost}/{encoded}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Mapping local file preview root {Root} failed; falling back to a file URI.", root);
            SetAddress(filePath);
            _core.Navigate(fileUri.AbsoluteUri);
        }
    }

    private void ShowStartPage()
    {
        if (_core is null)
        {
            return;
        }

        _lastSystemUri = null;
        SetAddress(string.Empty);
        _core.NavigateToString(_startPageHtml);
        SetStatus(GetText("Loc.Browser.Ready"));
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_core is null)
        {
            return;
        }

        if (!IsAboutSource(e.Uri) && Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri))
        {
            SetAddress(FormatAddress(uri));
            _lastSystemUri = ToOpenableUri(uri);
        }

        SetStatus(GetText("Loc.Browser.Loading"));
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        var sourceText = _core?.Source;
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            return;
        }

        if (IsAboutSource(sourceText))
        {
            SetAddress(string.Empty);
            _lastSystemUri = null;
            return;
        }

        if (!Uri.TryCreate(sourceText, UriKind.Absolute, out var source))
        {
            return;
        }

        SetAddress(FormatAddress(source));
        _lastSystemUri = ToOpenableUri(source);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        UpdateNavigationState();
        if (e.IsSuccess)
        {
            SetStatus(IsPreviewSource(_core?.Source)
                ? GetText("Loc.Browser.LocalPreview")
                : GetText("Loc.Browser.Ready"));
            return;
        }

        if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled)
        {
            return;
        }

        SetStatus($"{GetText("Loc.Browser.LoadFailed")} ({e.WebErrorStatus})", isError: true);
    }

    private void OnHistoryChanged(object? sender, object e) => UpdateNavigationState();

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (string.IsNullOrWhiteSpace(e.Uri) || _core is null)
        {
            return;
        }

        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && IsPreviewUri(uri))
        {
            _core.Navigate(uri.AbsoluteUri);
            return;
        }

        NavigateInput(e.Uri);
    }

    private void OnStatusBarTextChanged(object? sender, object e)
    {
        HoverText.Text = _core?.StatusBarText ?? string.Empty;
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        e.Cancel = true;
        SetStatus(GetText("Loc.Browser.DownloadsUnsupported"), isError: true);
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        _logger.LogWarning("The built-in browser process reported a failure: {Kind}.", e.ProcessFailedKind);
        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
        {
            ShowInitError(GetText("Loc.Browser.ProcessFailed"), GetText("Loc.Browser.ProcessFailedDetail"));
        }
        else if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            SetStatus(GetText("Loc.Browser.LoadFailed"), isError: true);
        }
    }

    private void UpdateNavigationState()
    {
        var core = _core;
        BackButton.IsEnabled = core?.CanGoBack == true;
        ForwardButton.IsEnabled = core?.CanGoForward == true;
        ReloadButton.IsEnabled = core is not null;
    }

    private static bool IsAboutSource(string? source) =>
        string.IsNullOrWhiteSpace(source) || source.StartsWith("about:", StringComparison.OrdinalIgnoreCase);

    private bool IsPreviewUri(Uri? uri) =>
        uri is not null
        && string.Equals(uri.Host, PreviewHost, StringComparison.OrdinalIgnoreCase)
        && _localMapRoot is not null;

    private bool IsPreviewSource(string? source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && IsPreviewUri(uri);

    private string FormatAddress(Uri uri)
    {
        if (IsPreviewUri(uri) && _localMapRoot is not null)
        {
            var relative = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            return Path.GetFullPath(Path.Combine(_localMapRoot, relative));
        }

        return uri.IsFile ? uri.LocalPath : uri.AbsoluteUri;
    }

    private Uri? ToOpenableUri(Uri uri)
    {
        if (IsPreviewUri(uri) && _localMapRoot is not null)
        {
            var path = FormatAddress(uri);
            return Uri.TryCreate(path, UriKind.Absolute, out var fileUri) ? fileUri : null;
        }

        return uri.IsFile || uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps
            ? uri
            : null;
    }

    private void SetAddress(string address)
    {
        if (!string.Equals(AddressBox.Text, address, StringComparison.Ordinal))
        {
            AddressBox.Text = address;
        }

        UpdateAddressPlaceholder();
    }

    private void SetStatus(string text, bool isError = false)
    {
        StatusText.Text = text;
        var brushKey = isError ? "DangerBrush" : "TextMutedBrush";
        if (TryFindResource(brushKey) is Brush brush)
        {
            StatusText.Foreground = brush;
        }
    }

    private static string GetText(string key) => UiTextCatalog.Get(LocalizationService.ActiveLanguage, key);

    private void UpdateAddressPlaceholder()
    {
        AddressPlaceholder.Visibility = string.IsNullOrEmpty(AddressBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddressBoxTextChanged(object sender, TextChangedEventArgs e) => UpdateAddressPlaceholder();

    private void AddressBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            NavigateInput(AddressBox.Text);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            var sourceText = _core?.Source;
            var address = !IsAboutSource(sourceText) && Uri.TryCreate(sourceText, UriKind.Absolute, out var source)
                ? FormatAddress(source)
                : string.Empty;
            SetAddress(address);
            AddressBox.SelectAll();
            e.Handled = true;
        }
    }

    private void GoClick(object sender, RoutedEventArgs e) => NavigateInput(AddressBox.Text);

    private void BackClick(object sender, RoutedEventArgs e)
    {
        if (_core?.CanGoBack == true)
        {
            _core.GoBack();
        }
    }

    private void ForwardClick(object sender, RoutedEventArgs e)
    {
        if (_core?.CanGoForward == true)
        {
            _core.GoForward();
        }
    }

    private void ReloadClick(object sender, RoutedEventArgs e) => _core?.Reload();

    private void HomeClick(object sender, RoutedEventArgs e) => ShowStartPage();

    private void OpenFileClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = GetText("Loc.Browser.FileFilter"),
            CheckFileExists = true,
            Multiselect = false,
        };
        var workspaceRoot = WorkspaceRoot;
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            dialog.InitialDirectory = workspaceRoot;
        }

        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            OpenTarget(dialog.FileName);
        }
    }

    private void OpenInSystemClick(object sender, RoutedEventArgs e)
    {
        if (_lastSystemUri is null)
        {
            SetStatus(GetText("Loc.Browser.NothingToOpen"), isError: true);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_lastSystemUri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Opening {Uri} in the default browser failed.", _lastSystemUri);
            SetStatus(GetText("Loc.Browser.OpenInSystemFailed"), isError: true);
        }
    }

    private void PanelPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            AddressBox.Focus();
            AddressBox.SelectAll();
            e.Handled = true;
        }
        else if ((e.Key == Key.R && Keyboard.Modifiers == ModifierKeys.Control)
            || (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None))
        {
            _core?.Reload();
            e.Handled = true;
        }
        else if (e.Key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt && _core?.CanGoBack == true)
        {
            _core.GoBack();
            e.Handled = true;
        }
        else if (e.Key == Key.Right && Keyboard.Modifiers == ModifierKeys.Alt && _core?.CanGoForward == true)
        {
            _core.GoForward();
            e.Handled = true;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _closed = true;
        if (_core is not null)
        {
            _core.NavigationStarting -= OnNavigationStarting;
            _core.SourceChanged -= OnSourceChanged;
            _core.NavigationCompleted -= OnNavigationCompleted;
            _core.HistoryChanged -= OnHistoryChanged;
            _core.NewWindowRequested -= OnNewWindowRequested;
            _core.StatusBarTextChanged -= OnStatusBarTextChanged;
            _core.DownloadStarting -= OnDownloadStarting;
            _core.ProcessFailed -= OnProcessFailed;
            _core = null;
        }

        try
        {
            Web.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Disposing the built-in browser control failed.");
        }
    }

    private static string BuildStartPageHtml()
    {
        var language = LocalizationService.ActiveLanguage;
        var heading = WebUtility.HtmlEncode(UiTextCatalog.Get(language, "Loc.Browser.StartHeading"));
        var body = WebUtility.HtmlEncode(UiTextCatalog.Get(language, "Loc.Browser.StartBody"));
        var hint = WebUtility.HtmlEncode(UiTextCatalog.Get(language, "Loc.Browser.StartHint"));
        return $$"""
            <!doctype html>
            <html lang="{{WebUtility.HtmlEncode(language)}}">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>MOSMOS Browser</title>
              <style>
                :root { color-scheme: dark; }
                * { box-sizing: border-box; }
                body {
                  margin: 0; min-height: 100vh; display: grid; place-items: center;
                  background: radial-gradient(circle at 50% 20%, #1b1a16 0%, #09090b 58%);
                  color: #f5f5f7; font-family: "Segoe UI", system-ui, sans-serif;
                }
                main { max-width: 700px; padding: 48px 36px; text-align: center; }
                .mark { font: 600 12px/1 Consolas, monospace; letter-spacing: .18em; color: #e2a44c; }
                h1 { margin: 14px 0 12px; font-size: 32px; line-height: 1.15; font-weight: 600; }
                p { margin: 0 auto; max-width: 580px; color: #c8c8d0; font-size: 15px; line-height: 1.65; }
                .hint {
                  margin-top: 26px; display: inline-block; padding: 10px 14px; border-radius: 8px;
                  border: 1px solid #2b2b32; background: #111114; color: #e2a44c;
                  font: 13px/1.5 Consolas, monospace;
                }
              </style>
            </head>
            <body>
              <main>
                <div class="mark">MOSMOS / WEB PREVIEW</div>
                <h1>{{heading}}</h1>
                <p>{{body}}</p>
                <div class="hint">{{hint}}</div>
              </main>
            </body>
            </html>
            """;
    }
}
