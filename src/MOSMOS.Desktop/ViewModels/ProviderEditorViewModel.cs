using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Localization;
using MOSMOS.Models;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>Detection state of a built-in local engine preset while the settings panel is open.</summary>
public enum ProviderDetectionState
{
    Unknown,
    Checking,
    Detected,
    NotDetected,
}

/// <summary>Editable copy of one provider configuration while the settings panel is open.</summary>
public sealed class ProviderEditorViewModel : ObservableObject
{
    private string _displayName;
    private string _baseUrl;
    private string _apiKey;
    private bool _isEnabled;
    private string _timeoutSecondsText;
    private string _language = AppSettingsDefaults.DefaultLanguage;
    private string _contextWindowTokensText;
    private string _maxOutputTokensText;
    private string _reasoningEffort;
    private string _keepAlive;
    private ProviderDetectionState _detectionState;
    private int _modelCount;
    private bool _isExpanded;

    public ProviderEditorViewModel(ProviderConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        Id = configuration.Id;
        Kind = configuration.Kind;
        IsAutoDetected = configuration.IsAutoDetected;
        OriginalIsEnabled = configuration.IsEnabled;
        OriginalApiKey = configuration.ApiKey;
        IsPreset = LocalProviderPresets.Find(configuration.Id) is not null;
        _displayName = configuration.DisplayName;
        _baseUrl = configuration.BaseUrl;
        _apiKey = configuration.ApiKey;
        _isEnabled = configuration.IsEnabled;
        _timeoutSecondsText = configuration.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _contextWindowTokensText = configuration.ContextWindowTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        _maxOutputTokensText = configuration.MaxOutputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        _reasoningEffort = configuration.ReasoningEffort;
        _keepAlive = configuration.KeepAlive;
    }

    public string Id { get; }

    public ProviderKind Kind { get; }

    public bool IsAutoDetected { get; }

    public bool OriginalIsEnabled { get; }

    /// <summary>The API key loaded from settings when the panel opened; used to detect a newly entered key.</summary>
    public string OriginalApiKey { get; }

    /// <summary>True for the built-in Ollama, LM Studio and Strata engine presets.</summary>
    public bool IsPreset { get; }

    /// <summary>Whether the card body is unfolded; cards start folded so the list stays compact.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public string KindBadgeLabel => Kind switch
    {
        ProviderKind.Ollama => "Ollama",
        ProviderKind.Anthropic => "Anthropic",
        ProviderKind.Gemini => "Gemini",
        _ => "OpenAI-compatible",
    };

    public string? BaseUrlHint => LocalProviderPresets.Find(Id) is { } preset
        ? preset.Description
        : CloudProviderPresets.Find(Id) is { } cloudPreset
            ? cloudPreset.Description
            : Kind switch
            {
                ProviderKind.Ollama => UiTextCatalog.Get(_language, "Loc.Provider.CustomUrlExample"),
                ProviderKind.Anthropic => UiTextCatalog.Get(_language, "Loc.Provider.BaseUrlNoV1Hint"),
                ProviderKind.Gemini => "Include the API version prefix, for example https://generativelanguage.googleapis.com/v1beta",
                _ => UiTextCatalog.Get(_language, "Loc.Provider.BaseUrlVersionHint"),
            };

    /// <summary>API keys are required for hosted providers and optional for local engines.</summary>
    public string ApiKeyLabel => UiTextCatalog.Get(_language, IsPreset || IsLocalBaseUrl(BaseUrl) ? "Loc.Provider.ApiKeyOptional" : "Loc.Provider.ApiKey");

    public void SetLanguage(string? language)
    {
        var normalized = AppSettingsDefaults.IsKnownLanguage(language) ? AppSettingsDefaults.NormalizeLanguage(language) : AppSettingsDefaults.DefaultLanguage;
        if (_language == normalized)
        {
            return;
        }

        _language = normalized;
        OnPropertyChanged(nameof(BaseUrlHint));
        OnPropertyChanged(nameof(ApiKeyLabel));
        OnPropertyChanged(nameof(DetectionLabel));
        OnPropertyChanged(nameof(StatusLabel));
    }

    private static bool IsLocalBaseUrl(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback
            || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    public ProviderDetectionState DetectionState
    {
        get => _detectionState;
        private set
        {
            if (SetProperty(ref _detectionState, value))
            {
                OnPropertyChanged(nameof(ShowDetectionStatus));
                OnPropertyChanged(nameof(IsChecking));
                OnPropertyChanged(nameof(IsDetectedState));
                OnPropertyChanged(nameof(IsNotDetectedState));
                OnPropertyChanged(nameof(DetectionLabel));
            }
        }
    }

    public int ModelCount
    {
        get => _modelCount;
        private set
        {
            if (SetProperty(ref _modelCount, value))
            {
                OnPropertyChanged(nameof(DetectionLabel));
            }
        }
    }

    public bool ShowDetectionStatus => IsPreset && DetectionState != ProviderDetectionState.Unknown;

    public bool IsChecking => DetectionState == ProviderDetectionState.Checking;

    public bool IsDetectedState => DetectionState == ProviderDetectionState.Detected;

    public bool IsNotDetectedState => DetectionState == ProviderDetectionState.NotDetected;

    public string DetectionLabel => DetectionState switch
    {
        ProviderDetectionState.Checking => UiTextCatalog.Get(_language, "Loc.Provider.Checking"),
        ProviderDetectionState.Detected => ModelCount > 0
            ? string.Format(UiTextCatalog.Get(_language, "Loc.Provider.RunningFormat"), ModelCount)
            : UiTextCatalog.Get(_language, "Loc.Provider.RunningNoModels"),
        ProviderDetectionState.NotDetected => UiTextCatalog.Get(_language, "Loc.Provider.NotDetected"),
        _ => string.Empty,
    };

    public string StatusLabel => ShowDetectionStatus ? DetectionLabel : string.Empty;

    public void SetChecking()
    {
        ModelCount = 0;
        DetectionState = ProviderDetectionState.Checking;
    }

    public void ApplyStatus(LocalProviderStatus? status)
    {
        if (status is null)
        {
            ClearStatus();
            return;
        }

        ModelCount = status.ModelCount;
        DetectionState = status.IsDetected ? ProviderDetectionState.Detected : ProviderDetectionState.NotDetected;
    }

    public void ClearStatus()
    {
        ModelCount = 0;
        DetectionState = ProviderDetectionState.Unknown;
    }

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public string BaseUrl
    {
        get => _baseUrl;
        set
        {
            if (SetProperty(ref _baseUrl, value))
            {
                OnPropertyChanged(nameof(ApiKeyLabel));
            }
        }
    }

    public string ApiKey
    {
        get => _apiKey;
        set => SetProperty(ref _apiKey, value);
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                OnPropertyChanged(nameof(WillBecomeManual));
            }
        }
    }

    /// <summary>True when this provider will stop being auto-detected because the user changed its enabled state.</summary>
    public bool WillBecomeManual => IsAutoDetected && IsEnabled != OriginalIsEnabled;

    public string TimeoutSecondsText
    {
        get => _timeoutSecondsText;
        set => SetProperty(ref _timeoutSecondsText, value);
    }

    public string ContextWindowTokensText
    {
        get => _contextWindowTokensText;
        set => SetProperty(ref _contextWindowTokensText, value);
    }

    public string MaxOutputTokensText
    {
        get => _maxOutputTokensText;
        set => SetProperty(ref _maxOutputTokensText, value);
    }

    public string ReasoningEffort
    {
        get => _reasoningEffort;
        set => SetProperty(ref _reasoningEffort, value);
    }

    public string KeepAlive
    {
        get => _keepAlive;
        set => SetProperty(ref _keepAlive, value);
    }
}
