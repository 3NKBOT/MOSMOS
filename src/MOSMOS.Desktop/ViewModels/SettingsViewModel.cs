using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Validation;
using MOSMOS.Desktop.Services;
using MOSMOS.Desktop.ViewModels;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>Editable settings draft. Nothing is written until Save succeeds validation and persistence.</summary>
public sealed class SettingsViewModel : ObservableObject
{
    public const int GeneralSectionIndex = 0;
    public const int AppearanceSectionIndex = 1;
    public const int ProvidersSectionIndex = 2;
    public const int GenerationSectionIndex = 3;
    public const int AgentSectionIndex = 4;
    public const int InternetSectionIndex = 5;
    public const int PermissionsSectionIndex = 6;
    public const int ContextSectionIndex = 7;

    private readonly ISettingsService _settingsService;
    private readonly ILocalProviderDetector _localProviderDetector;
    private readonly ThemeService _themeService;
    private readonly LocalizationService _localizationService;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly AsyncRelayCommand _saveCommand;
    private readonly AsyncRelayCommand _scanCommand;
    private readonly RelayCommand _addProviderCommand;
    private readonly RelayCommand _removeProviderCommand;
    private readonly RelayCommand _expandAllProvidersCommand;
    private readonly RelayCommand _collapseAllProvidersCommand;
    private readonly HashSet<string> _hiddenPresetIds = new(StringComparer.OrdinalIgnoreCase);
    private ProviderTemplateOption _selectedProviderTemplate;

    private string _systemPrompt = string.Empty;
    private double _temperature;
    private string _selectedTheme = AppSettingsDefaults.DefaultTheme;
    private string _selectedInterfaceFont = AppSettingsDefaults.DefaultInterfaceFont;
    private string _selectedConversationWidth = AppSettingsDefaults.DefaultConversationWidth;
    private string _selectedLanguage = AppSettingsDefaults.DefaultLanguage;
    private string _selectedTextSize = AppSettingsDefaults.DefaultTextSize;
    private string _selectedCodePreviewTheme = AppSettingsDefaults.DefaultCodePreviewTheme;
    private bool _compactConversation;
    private bool _showDraftingGrid = true;
    private bool _chatBackgroundPattern = true;
    private bool _reducedMotion;
    private string _agentMaxIterationsText = AppSettingsDefaults.DefaultAgentMaxIterations.ToString(CultureInfo.InvariantCulture);
    private string _agentMaxTotalTokensText = AppSettingsDefaults.DefaultAgentMaxTotalTokens.ToString(CultureInfo.InvariantCulture);
    private string _requestRetriesText = AppSettingsDefaults.DefaultRequestRetries.ToString(CultureInfo.InvariantCulture);
    private string _contextReferenceBudgetText = AppSettingsDefaults.DefaultContextReferenceBudgetCharacters.ToString(CultureInfo.InvariantCulture);
    private string _fallbackProviderId = string.Empty;
    private string _fallbackModelId = string.Empty;
    private string _validationMessage = string.Empty;
    private bool _isSaving;
    private bool _autoDetectLocalProviders = true;
    private bool _internetAccessEnabled;
    private bool _subagentsEnabled = true;
    private string _subagentConcurrencyText = "1";
    private string _searchEndpoint = AppSettingsDefaults.DefaultSearchEndpoint;
    private string _webSearchProvider = AppSettingsDefaults.DefaultWebSearchProvider;
    private bool _autoRouteModels;
    private bool _mcpEnabled;
    private string _mcpServerUrl = string.Empty;
    private string _mcpAccessToken = string.Empty;
    private string _toolRulesText = string.Empty;
    private string _allowedCommandsText = string.Empty;
    private string _deniedCommandsText = string.Empty;
    private string _protectedPathsText = string.Empty;
    private string _trustedWorkspacePathsText = string.Empty;
    private bool _autoApproveSafeCommands;
    private bool _liteMode;
    private string _disabledToolsText = string.Empty;
    private string _compactionTriggerPercentText = AppSettingsDefaults.DefaultCompactionTriggerPercent.ToString(CultureInfo.InvariantCulture);
    private string _compactionTargetPercentText = AppSettingsDefaults.DefaultCompactionTargetPercent.ToString(CultureInfo.InvariantCulture);
    private bool _compactionMicrocompactEnabled = true;
    private bool _compactionModelSummaries = true;
    private string _utilityProviderId = string.Empty;
    private string _utilityModelId = string.Empty;
    private int _selectedSection;
    private bool _isScanning;
    private string _scanSummary = string.Empty;

    public SettingsViewModel(
        ISettingsService settingsService,
        ILocalProviderDetector localProviderDetector,
        ThemeService themeService,
        LocalizationService localizationService,
        ILogger<SettingsViewModel> logger)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _localProviderDetector = localProviderDetector ?? throw new ArgumentNullException(nameof(localProviderDetector));
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _localizationService = localizationService ?? throw new ArgumentNullException(nameof(localizationService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _selectedLanguage = AppSettingsDefaults.NormalizeLanguage(settingsService.Current.Language);
        _localizationService.LanguageChanged += (_, _) =>
        {
            if (!string.Equals(_selectedLanguage, _localizationService.CurrentLanguage, StringComparison.Ordinal))
            {
                _selectedLanguage = AppSettingsDefaults.NormalizeLanguage(_localizationService.CurrentLanguage);
                OnPropertyChanged(nameof(SelectedLanguage));
            }
            foreach (var provider in Providers)
            {
                provider.SetLanguage(_localizationService.CurrentLanguage);
            }
            OnPropertyChanged(nameof(ProviderCountLabel));
            LanguageChanged?.Invoke(this, EventArgs.Empty);
        };
        Providers.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is null)
            {
                return;
            }
            foreach (var item in e.NewItems.OfType<ProviderEditorViewModel>())
            {
                item.SetLanguage(_localizationService.CurrentLanguage);
            }
        };
        _saveCommand = new AsyncRelayCommand(SaveAsync, () => !IsSaving, HandleCommandError);
        _scanCommand = new AsyncRelayCommand(ScanLocalEnginesAsync, () => !IsScanning, HandleCommandError);
        ProviderTemplates = BuildProviderTemplates();
        _selectedProviderTemplate = ProviderTemplates[0];
        _addProviderCommand = new RelayCommand(() => AddProvider(_selectedProviderTemplate));
        _removeProviderCommand = new RelayCommand(parameter => RemoveProvider(parameter as ProviderEditorViewModel));
        _expandAllProvidersCommand = new RelayCommand(() => SetAllProvidersExpanded(true));
        _collapseAllProvidersCommand = new RelayCommand(() => SetAllProvidersExpanded(false));
    }

    /// <summary>Raised after the new settings snapshot has been persisted successfully.</summary>
    public event EventHandler? Saved;

    /// <summary>Raised whenever the active interface language changes (preview or save).</summary>
    public event EventHandler? LanguageChanged;

    public ObservableCollection<ProviderEditorViewModel> Providers { get; } = [];

    /// <summary>Provider presets and custom protocol templates shown in the add-provider picker.</summary>
    public IReadOnlyList<ProviderTemplateOption> ProviderTemplates { get; }

    public ProviderTemplateOption SelectedProviderTemplate
    {
        get => _selectedProviderTemplate;
        set
        {
            if (value is not null && SetProperty(ref _selectedProviderTemplate, value))
            {
                OnPropertyChanged(nameof(SelectedProviderTemplateDescription));
            }
        }
    }

    public string SelectedProviderTemplateDescription => _selectedProviderTemplate.Description;

    public ICommand AddProviderCommand => _addProviderCommand;

    public ICommand RemoveProviderCommand => _removeProviderCommand;

    public ICommand ExpandAllProvidersCommand => _expandAllProvidersCommand;

    public ICommand CollapseAllProvidersCommand => _collapseAllProvidersCommand;

    public IReadOnlyList<ThemeOption> Themes => _themeService.Themes;

    /// <summary>Theme id in the draft. Changing it previews the theme immediately across the app.</summary>
    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            var normalized = AppSettingsDefaults.NormalizeTheme(value);
            if (SetProperty(ref _selectedTheme, normalized))
            {
                PreviewAppearance();
            }
        }
    }

    public IReadOnlyList<AppearanceOption> InterfaceFonts { get; } =
    [
        new(AppSettingsDefaults.InterfaceFontIds[0], "Workbench (default)"),
        new(AppSettingsDefaults.InterfaceFontIds[1], "Classic Windows"),
        new(AppSettingsDefaults.InterfaceFontIds[2], "Monospace"),
        new(AppSettingsDefaults.InterfaceFontIds[3], "Editorial Serif"),
    ];

    public IReadOnlyList<AppearanceOption> ConversationWidths { get; } =
    [
        new(AppSettingsDefaults.ConversationWidthIds[0], "Narrow · 640 px"),
        new(AppSettingsDefaults.ConversationWidthIds[1], "Balanced · 880 px"),
        new(AppSettingsDefaults.ConversationWidthIds[2], "Wide · 1,080 px"),
        new(AppSettingsDefaults.ConversationWidthIds[3], "Full width"),
    ];

    public IReadOnlyList<AppearanceOption> LanguageOptions { get; } =
    [
        new("en", "English"),
        new("fr", "Français"),
        new("ar", "العربية"),
    ];

    public IReadOnlyList<AppearanceOption> TextSizes { get; } =
    [
        new("small", "Small · 90%"),
        new("default", "Default · 100%"),
        new("large", "Large · 112%"),
        new("xlarge", "Extra large · 125%"),
    ];

    public IReadOnlyList<CodePreviewThemeOption> CodePreviewThemes => _themeService.CodePreviewThemes;

    public string SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            var normalized = AppSettingsDefaults.IsKnownLanguage(value) ? AppSettingsDefaults.NormalizeLanguage(value) : AppSettingsDefaults.DefaultLanguage;
            if (SetProperty(ref _selectedLanguage, normalized))
            {
                PreviewAppearance();
            }
        }
    }

    public string SelectedTextSize
    {
        get => _selectedTextSize;
        set
        {
            var normalized = AppSettingsDefaults.NormalizeTextSize(value);
            if (SetProperty(ref _selectedTextSize, normalized))
            {
                PreviewAppearance();
            }
        }
    }

    public string SelectedCodePreviewTheme
    {
        get => _selectedCodePreviewTheme;
        set
        {
            var normalized = AppSettingsDefaults.NormalizeCodePreviewTheme(value);
            if (SetProperty(ref _selectedCodePreviewTheme, normalized))
            {
                PreviewAppearance();
            }
        }
    }

    public string SelectedInterfaceFont
    {
        get => _selectedInterfaceFont;
        set
        {
            var normalized = AppSettingsDefaults.NormalizeInterfaceFont(value);
            if (SetProperty(ref _selectedInterfaceFont, normalized))
            {
                PreviewAppearance();
            }
        }
    }

    public string SelectedConversationWidth
    {
        get => _selectedConversationWidth;
        set
        {
            var normalized = AppSettingsDefaults.NormalizeConversationWidth(value);
            if (SetProperty(ref _selectedConversationWidth, normalized))
            {
                PreviewAppearance();
            }
        }
    }

    public bool CompactConversation
    {
        get => _compactConversation;
        set
        {
            if (SetProperty(ref _compactConversation, value))
            {
                PreviewAppearance();
            }
        }
    }

    public bool ShowDraftingGrid
    {
        get => _showDraftingGrid;
        set
        {
            if (SetProperty(ref _showDraftingGrid, value))
            {
                PreviewAppearance();
            }
        }
    }

    public bool ChatBackgroundPattern
    {
        get => _chatBackgroundPattern;
        set => SetProperty(ref _chatBackgroundPattern, value);
    }

    public bool ReducedMotion
    {
        get => _reducedMotion;
        set
        {
            if (SetProperty(ref _reducedMotion, value))
            {
                PreviewAppearance();
            }
        }
    }

    public ICommand SaveCommand => _saveCommand;

    public ICommand ScanCommand => _scanCommand;

    public bool AutoDetectLocalProviders
    {
        get => _autoDetectLocalProviders;
        set => SetProperty(ref _autoDetectLocalProviders, value);
    }

    public bool SubagentsEnabled
    {
        get => _subagentsEnabled;
        set => SetProperty(ref _subagentsEnabled, value);
    }

    public string SubagentConcurrencyText
    {
        get => _subagentConcurrencyText;
        set => SetProperty(ref _subagentConcurrencyText, value);
    }

    public bool InternetAccessEnabled
    {
        get => _internetAccessEnabled;
        set => SetProperty(ref _internetAccessEnabled, value);
    }

    public string SearchEndpoint
    {
        get => _searchEndpoint;
        set => SetProperty(ref _searchEndpoint, value);
    }

    public string WebSearchProvider
    {
        get => _webSearchProvider;
        set
        {
            if (SetProperty(ref _webSearchProvider, value))
            {
                OnPropertyChanged(nameof(IsSearxngSearchProvider));
            }
        }
    }

    public bool IsSearxngSearchProvider =>
        AppSettingsDefaults.IsSearxngWebSearchProvider(_webSearchProvider);

    public IReadOnlyList<WebSearchProviderOption> WebSearchProviders { get; } =
    [
        new(AppSettingsDefaults.DuckDuckGoSearchProvider, "DuckDuckGo (no setup)"),
        new(AppSettingsDefaults.SearxngSearchProvider, "SearXNG instance"),
    ];

    public bool AutoRouteModels
    {
        get => _autoRouteModels;
        set => SetProperty(ref _autoRouteModels, value);
    }

    public bool McpEnabled
    {
        get => _mcpEnabled;
        set => SetProperty(ref _mcpEnabled, value);
    }

    public string McpServerUrl
    {
        get => _mcpServerUrl;
        set => SetProperty(ref _mcpServerUrl, value);
    }

    public string McpAccessToken
    {
        get => _mcpAccessToken;
        set => SetProperty(ref _mcpAccessToken, value);
    }

    public string SystemPrompt
    {
        get => _systemPrompt;
        set => SetProperty(ref _systemPrompt, value);
    }

    public double Temperature
    {
        get => _temperature;
        set => SetProperty(ref _temperature, value);
    }

    public string AgentMaxIterationsText
    {
        get => _agentMaxIterationsText;
        set => SetProperty(ref _agentMaxIterationsText, value);
    }

    public string AgentMaxTotalTokensText
    {
        get => _agentMaxTotalTokensText;
        set => SetProperty(ref _agentMaxTotalTokensText, value);
    }

    public string ToolRulesText
    {
        get => _toolRulesText;
        set => SetProperty(ref _toolRulesText, value);
    }

    public string AllowedCommandsText
    {
        get => _allowedCommandsText;
        set => SetProperty(ref _allowedCommandsText, value);
    }

    public string DeniedCommandsText
    {
        get => _deniedCommandsText;
        set => SetProperty(ref _deniedCommandsText, value);
    }

    public string ProtectedPathsText
    {
        get => _protectedPathsText;
        set => SetProperty(ref _protectedPathsText, value);
    }

    public string TrustedWorkspacePathsText
    {
        get => _trustedWorkspacePathsText;
        set => SetProperty(ref _trustedWorkspacePathsText, value);
    }

    public bool AutoApproveSafeCommands
    {
        get => _autoApproveSafeCommands;
        set => SetProperty(ref _autoApproveSafeCommands, value);
    }

    public bool LiteMode
    {
        get => _liteMode;
        set => SetProperty(ref _liteMode, value);
    }

    public string DisabledToolsText
    {
        get => _disabledToolsText;
        set => SetProperty(ref _disabledToolsText, value);
    }

    public string CompactionTriggerPercentText
    {
        get => _compactionTriggerPercentText;
        set => SetProperty(ref _compactionTriggerPercentText, value);
    }

    public string CompactionTargetPercentText
    {
        get => _compactionTargetPercentText;
        set => SetProperty(ref _compactionTargetPercentText, value);
    }

    public bool CompactionMicrocompactEnabled
    {
        get => _compactionMicrocompactEnabled;
        set => SetProperty(ref _compactionMicrocompactEnabled, value);
    }

    public bool CompactionModelSummaries
    {
        get => _compactionModelSummaries;
        set => SetProperty(ref _compactionModelSummaries, value);
    }

    public string UtilityProviderId
    {
        get => _utilityProviderId;
        set => SetProperty(ref _utilityProviderId, value);
    }

    public string UtilityModelId
    {
        get => _utilityModelId;
        set => SetProperty(ref _utilityModelId, value);
    }

    public string RequestRetriesText
    {
        get => _requestRetriesText;
        set => SetProperty(ref _requestRetriesText, value);
    }

    public string ContextReferenceBudgetText
    {
        get => _contextReferenceBudgetText;
        set => SetProperty(ref _contextReferenceBudgetText, value);
    }

    public string FallbackProviderId
    {
        get => _fallbackProviderId;
        set => SetProperty(ref _fallbackProviderId, value);
    }

    public string FallbackModelId
    {
        get => _fallbackModelId;
        set => SetProperty(ref _fallbackModelId, value);
    }

    public string ValidationMessage
    {
        get => _validationMessage;
        private set
        {
            if (SetProperty(ref _validationMessage, value))
            {
                OnPropertyChanged(nameof(HasValidationMessage));
            }
        }
    }

    public bool HasValidationMessage => !string.IsNullOrWhiteSpace(ValidationMessage);

    public bool IsSaving
    {
        get => _isSaving;
        private set
        {
            if (SetProperty(ref _isSaving, value))
            {
                _saveCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Selected page in the settings sidebar (bound to the navigation list's SelectedIndex).</summary>
    public int SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value))
            {
                OnPropertyChanged(nameof(IsGeneralSection));
                OnPropertyChanged(nameof(IsAppearanceSection));
                OnPropertyChanged(nameof(IsProvidersSection));
                OnPropertyChanged(nameof(IsGenerationSection));
                OnPropertyChanged(nameof(IsAgentSection));
                OnPropertyChanged(nameof(IsInternetSection));
                OnPropertyChanged(nameof(IsPermissionsSection));
                OnPropertyChanged(nameof(IsContextSection));
            }
        }
    }

    public bool IsGeneralSection => SelectedSection == GeneralSectionIndex;

    public bool IsAppearanceSection => SelectedSection == AppearanceSectionIndex;

    public bool IsProvidersSection => SelectedSection == ProvidersSectionIndex;

    public bool IsGenerationSection => SelectedSection == GenerationSectionIndex;

    public bool IsAgentSection => SelectedSection == AgentSectionIndex;

    public bool IsInternetSection => SelectedSection == InternetSectionIndex;

    public bool IsPermissionsSection => SelectedSection == PermissionsSectionIndex;

    public bool IsContextSection => SelectedSection == ContextSectionIndex;

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                _scanCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ScanSummary
    {
        get => _scanSummary;
        private set
        {
            if (SetProperty(ref _scanSummary, value))
            {
                OnPropertyChanged(nameof(HasScanSummary));
            }
        }
    }

    public bool HasScanSummary => !string.IsNullOrWhiteSpace(ScanSummary);

    public string ProviderCountLabel => AppSettingsDefaults.NormalizeLanguage(_selectedLanguage) switch
    {
        "fr" => $"{Providers.Count} fournisseur{(Providers.Count == 1 ? string.Empty : "s")} configuré{(Providers.Count == 1 ? string.Empty : "s")}",
        "ar" => $"{Providers.Count} مزوّد مُعدّ",
        _ => $"{Providers.Count} provider{(Providers.Count == 1 ? string.Empty : "s")} configured",
    };

    /// <summary>Copies the current persisted settings into the editable draft.</summary>
    public void LoadFromCurrent()
    {
        var settings = _settingsService.Current;
        Providers.Clear();
        foreach (var provider in settings.Providers)
        {
            Providers.Add(new ProviderEditorViewModel(provider));
        }

        // List supported local engines unless the user removed that preset, so it can be configured before it runs.
        _hiddenPresetIds.Clear();
        foreach (var hiddenId in settings.HiddenPresetIds ?? [])
        {
            _hiddenPresetIds.Add(hiddenId);
        }

        foreach (var preset in LocalProviderPresets.All)
        {
            if (_hiddenPresetIds.Contains(preset.Id))
            {
                continue;
            }

            if (Providers.All(editor => !string.Equals(editor.Id, preset.Id, StringComparison.OrdinalIgnoreCase)))
            {
                Providers.Add(new ProviderEditorViewModel(LocalProviderPresets.CreateConfiguration(preset, isEnabled: false)));
            }
        }

        ApplyKnownDetectionStatuses();

        AutoDetectLocalProviders = settings.AutoDetectLocalProviders;
        SystemPrompt = settings.SystemPrompt;
        Temperature = settings.Temperature;
        _selectedTheme = AppSettingsDefaults.NormalizeTheme(settings.Theme);
        _selectedInterfaceFont = AppSettingsDefaults.NormalizeInterfaceFont(settings.InterfaceFont);
        _selectedConversationWidth = AppSettingsDefaults.NormalizeConversationWidth(settings.ConversationWidth);
        _compactConversation = settings.CompactConversation;
        _showDraftingGrid = settings.ShowDraftingGrid;
        _chatBackgroundPattern = settings.ChatBackgroundPattern;
        _reducedMotion = settings.ReducedMotion;
        _selectedLanguage = AppSettingsDefaults.NormalizeLanguage(settings.Language);
        _selectedTextSize = AppSettingsDefaults.NormalizeTextSize(settings.TextSize);
        _selectedCodePreviewTheme = AppSettingsDefaults.NormalizeCodePreviewTheme(settings.CodePreviewTheme);
        OnPropertyChanged(nameof(SelectedTheme));
        OnPropertyChanged(nameof(SelectedInterfaceFont));
        OnPropertyChanged(nameof(SelectedConversationWidth));
        OnPropertyChanged(nameof(CompactConversation));
        OnPropertyChanged(nameof(ShowDraftingGrid));
        OnPropertyChanged(nameof(ChatBackgroundPattern));
        OnPropertyChanged(nameof(ReducedMotion));
        OnPropertyChanged(nameof(SelectedLanguage));
        OnPropertyChanged(nameof(SelectedTextSize));
        OnPropertyChanged(nameof(SelectedCodePreviewTheme));
        AgentMaxIterationsText = settings.AgentMaxIterations.ToString(CultureInfo.InvariantCulture);
        AgentMaxTotalTokensText = settings.AgentMaxTotalTokens.ToString(CultureInfo.InvariantCulture);
        RequestRetriesText = settings.RequestRetries.ToString(CultureInfo.InvariantCulture);
        ContextReferenceBudgetText = settings.ContextReferenceBudgetCharacters.ToString(CultureInfo.InvariantCulture);
        FallbackProviderId = settings.FallbackProviderId ?? string.Empty;
        FallbackModelId = settings.FallbackModelId ?? string.Empty;
        SubagentsEnabled = settings.SubagentsEnabled;
        SubagentConcurrencyText = settings.SubagentConcurrency.ToString(CultureInfo.InvariantCulture);
        InternetAccessEnabled = settings.InternetAccessEnabled;
        WebSearchProvider = AppSettingsDefaults.NormalizeWebSearchProvider(settings.WebSearchProvider);
        SearchEndpoint = settings.SearchEndpoint;
        AutoRouteModels = settings.AutoRouteModels;
        McpEnabled = settings.McpEnabled;
        McpServerUrl = settings.McpServerUrl ?? string.Empty;
        McpAccessToken = settings.McpAccessToken;
        ToolRulesText = JoinLines((settings.ToolPermissionRules ?? []).Select(FormatRule));
        AllowedCommandsText = JoinLines(settings.AllowedCommands);
        DeniedCommandsText = JoinLines(settings.DeniedCommands);
        ProtectedPathsText = JoinLines(settings.ProtectedPaths);
        TrustedWorkspacePathsText = JoinLines(settings.TrustedWorkspacePaths);
        AutoApproveSafeCommands = settings.AutoApproveSafeCommands;
        LiteMode = settings.LiteMode;
        DisabledToolsText = JoinLines(settings.DisabledTools);
        CompactionTriggerPercentText = settings.CompactionTriggerPercent.ToString(CultureInfo.InvariantCulture);
        CompactionTargetPercentText = settings.CompactionTargetPercent.ToString(CultureInfo.InvariantCulture);
        CompactionMicrocompactEnabled = settings.CompactionMicrocompactEnabled;
        CompactionModelSummaries = settings.CompactionModelSummaries;
        UtilityProviderId = settings.UtilityProviderId ?? string.Empty;
        UtilityModelId = settings.UtilityModelId ?? string.Empty;
        ValidationMessage = string.Empty;
        ScanSummary = string.Empty;
        IsScanning = false;
        OnPropertyChanged(nameof(ProviderCountLabel));

        if (InternetAccessEnabled && IsSearxngSearchProvider &&
            (!Uri.TryCreate(SearchEndpoint.Trim(), UriKind.Absolute, out var endpoint) ||
             (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps) ||
             !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment)))
        {
            ValidationMessage = "Enter a valid SearXNG base URL, such as http://localhost:8080.";
        }
    }

    /// <summary>Restores every persisted appearance preference when the settings sheet closes without saving.</summary>
    public void CancelAppearancePreview()
    {
        var persisted = _settingsService.Current;
        _selectedTheme = AppSettingsDefaults.NormalizeTheme(persisted.Theme);
        _selectedInterfaceFont = AppSettingsDefaults.NormalizeInterfaceFont(persisted.InterfaceFont);
        _selectedConversationWidth = AppSettingsDefaults.NormalizeConversationWidth(persisted.ConversationWidth);
        _compactConversation = persisted.CompactConversation;
        _showDraftingGrid = persisted.ShowDraftingGrid;
        _chatBackgroundPattern = persisted.ChatBackgroundPattern;
        _reducedMotion = persisted.ReducedMotion;
        _selectedLanguage = AppSettingsDefaults.NormalizeLanguage(persisted.Language);
        _selectedTextSize = AppSettingsDefaults.NormalizeTextSize(persisted.TextSize);
        _selectedCodePreviewTheme = AppSettingsDefaults.NormalizeCodePreviewTheme(persisted.CodePreviewTheme);
        OnPropertyChanged(nameof(SelectedTheme));
        OnPropertyChanged(nameof(SelectedInterfaceFont));
        OnPropertyChanged(nameof(SelectedConversationWidth));
        OnPropertyChanged(nameof(CompactConversation));
        OnPropertyChanged(nameof(ShowDraftingGrid));
        OnPropertyChanged(nameof(ChatBackgroundPattern));
        OnPropertyChanged(nameof(ReducedMotion));
        OnPropertyChanged(nameof(SelectedLanguage));
        OnPropertyChanged(nameof(SelectedTextSize));
        OnPropertyChanged(nameof(SelectedCodePreviewTheme));
        _themeService.Apply(persisted);
        _localizationService.Apply(persisted.Language);
    }

    private void PreviewAppearance()
    {
        _themeService.Apply(
            _selectedTheme,
            _selectedInterfaceFont,
            _selectedConversationWidth,
            _compactConversation,
            _showDraftingGrid,
            _reducedMotion,
            _selectedTextSize,
            _selectedCodePreviewTheme);
        _localizationService.Apply(_selectedLanguage);
    }

    /// <summary>
    /// Probes the local engines without changing saved settings and refreshes the status pills in the draft.
    /// Safe to call fire-and-forget: errors are reported through <see cref="ScanSummary"/> and the log.
    /// </summary>
    public async Task ScanLocalEnginesAsync()
    {
        if (IsScanning)
        {
            return;
        }

        IsScanning = true;
        ScanSummary = "Checking local engines…";
        foreach (var provider in Providers.Where(provider => provider.IsPreset))
        {
            provider.SetChecking();
        }

        try
        {
            var result = await _localProviderDetector.ScanAsync(applyChanges: false);
            foreach (var provider in Providers.Where(provider => provider.IsPreset))
            {
                provider.ApplyStatus(result.Find(provider.Id));
            }

            var detected = result.Statuses.Where(status => status.IsDetected).Select(status => status.DisplayName).ToArray();
            ScanSummary = detected.Length == 0
                ? "No local engines detected. Start Ollama, LM Studio or Strata and scan again."
                : $"Detected: {string.Join(", ", detected)}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Scanning local AI engines failed.");
            ScanSummary = $"Could not scan local engines: {ex.Message}";
            foreach (var provider in Providers.Where(provider => provider.IsPreset))
            {
                provider.ClearStatus();
            }
        }
        finally
        {
            IsScanning = false;
        }
    }

    private void ApplyKnownDetectionStatuses()
    {
        var lastResult = _localProviderDetector.LastResult;
        foreach (var provider in Providers.Where(provider => provider.IsPreset))
        {
            provider.ApplyStatus(lastResult?.Find(provider.Id));
        }
    }

    private static IReadOnlyList<ProviderTemplateOption> BuildProviderTemplates()
    {
        var templates = new List<ProviderTemplateOption>();
        foreach (var preset in CloudProviderPresets.All)
        {
            templates.Add(new ProviderTemplateOption(
                "preset:" + preset.Id,
                $"{preset.DisplayName} (API key)",
                preset.DisplayName,
                preset.Description,
                preset.Id,
                preset.Kind,
                preset.DefaultBaseUrl,
                IsLocalPreset: false));
        }

        foreach (var preset in LocalProviderPresets.All)
        {
            templates.Add(new ProviderTemplateOption(
                "preset:" + preset.Id,
                preset.DisplayName,
                preset.DisplayName,
                preset.Description,
                preset.Id,
                preset.Kind,
                preset.DefaultBaseUrl,
                IsLocalPreset: true));
        }

        templates.Add(new ProviderTemplateOption(
            "custom:openai",
            "Custom: OpenAI-compatible API",
            "Custom OpenAI-compatible",
            "Any server that speaks the OpenAI chat completions API. Enter its base URL (usually ending in /v1) and an optional API key.",
            null,
            ProviderKind.OpenAiCompatible,
            "https://api.openai.com/v1",
            IsLocalPreset: false));
        templates.Add(new ProviderTemplateOption(
            "custom:anthropic",
            "Custom: Anthropic Messages API",
            "Custom Anthropic",
            "Any server that speaks the Anthropic Messages API. Enter its base URL without /v1 and its API key.",
            null,
            ProviderKind.Anthropic,
            "https://api.anthropic.com",
            IsLocalPreset: false));
        templates.Add(new ProviderTemplateOption(
            "custom:gemini",
            "Custom: Google Gemini API",
            "Custom Gemini",
            "Any endpoint that speaks the Google Gemini API. Include the version prefix, for example /v1beta.",
            null,
            ProviderKind.Gemini,
            "https://generativelanguage.googleapis.com/v1beta",
            IsLocalPreset: false));
        templates.Add(new ProviderTemplateOption(
            "custom:ollama",
            "Custom: Ollama API",
            "Custom Ollama",
            "Any Ollama server, local or remote. Enter the base URL without /v1, for example http://localhost:11434.",
            null,
            ProviderKind.Ollama,
            "http://localhost:11434",
            IsLocalPreset: false));

        return templates;
    }

    private void AddProvider(ProviderTemplateOption? template)
    {
        if (template is null)
        {
            return;
        }

        string id;
        if (template.PresetId is not null)
        {
            if (Providers.Any(editor => string.Equals(editor.Id, template.PresetId, StringComparison.OrdinalIgnoreCase)))
            {
                ValidationMessage = $"Provider '{template.ProviderName}' is already in the list.";
                return;
            }

            id = template.PresetId;
            _hiddenPresetIds.Remove(id);
        }
        else
        {
            id = GenerateCustomProviderId(template.Kind);
        }

        var configuration = new ProviderConfiguration
        {
            Id = id,
            DisplayName = template.ProviderName,
            Kind = template.Kind,
            BaseUrl = template.DefaultBaseUrl,
            ApiKey = string.Empty,
            IsEnabled = !template.IsLocalPreset,
            IsAutoDetected = template.IsLocalPreset,
            TimeoutSeconds = 120,
        };

        SetAllProvidersExpanded(false);
        Providers.Add(new ProviderEditorViewModel(configuration) { IsExpanded = true });
        ValidationMessage = string.Empty;
        OnPropertyChanged(nameof(ProviderCountLabel));
    }

    private void SetAllProvidersExpanded(bool isExpanded)
    {
        foreach (var editor in Providers)
        {
            editor.IsExpanded = isExpanded;
        }
    }

    private string GenerateCustomProviderId(ProviderKind kind)
    {
        var prefix = kind switch
        {
            ProviderKind.Anthropic => "custom-anthropic",
            ProviderKind.Gemini => "custom-google-gemini",
            ProviderKind.Ollama => "custom-ollama",
            _ => "custom-openai",
        };

        if (Providers.All(editor => !string.Equals(editor.Id, prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return prefix;
        }

        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{prefix}-{suffix}";
            if (Providers.All(editor => !string.Equals(editor.Id, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }
    }

    private void RemoveProvider(ProviderEditorViewModel? editor)
    {
        if (editor is null || !Providers.Remove(editor))
        {
            return;
        }

        if (LocalProviderPresets.Find(editor.Id) is not null)
        {
            _hiddenPresetIds.Add(editor.Id);
        }

        if (string.Equals(FallbackProviderId.Trim(), editor.Id, StringComparison.OrdinalIgnoreCase))
        {
            FallbackProviderId = string.Empty;
            FallbackModelId = string.Empty;
        }

        if (string.Equals(UtilityProviderId.Trim(), editor.Id, StringComparison.OrdinalIgnoreCase))
        {
            UtilityProviderId = string.Empty;
            UtilityModelId = string.Empty;
        }

        ValidationMessage = string.Empty;
        OnPropertyChanged(nameof(ProviderCountLabel));
    }

    private async Task SaveAsync()
    {
        if (IsSaving)
        {
            return;
        }

        ValidationMessage = string.Empty;
        if (!int.TryParse(SubagentConcurrencyText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var subagentConcurrency) ||
            subagentConcurrency is < 1 or > 3)
        {
            ValidationMessage = "Subagent concurrency must be between 1 and 3.";
            return;
        }
        if (!int.TryParse(AgentMaxIterationsText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxIterations)
            || maxIterations < AppSettingsDefaults.MinimumAgentMaxIterations
            || maxIterations > AppSettingsDefaults.MaximumAgentMaxIterations)
        {
            ValidationMessage = $"Agent iterations must be 0 (unlimited) or between 1 and {AppSettingsDefaults.MaximumAgentMaxIterations}.";
            return;
        }
        if (!int.TryParse(AgentMaxTotalTokensText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxTotalTokens)
            || maxTotalTokens < AppSettingsDefaults.MinimumAgentMaxTotalTokens
            || maxTotalTokens > AppSettingsDefaults.MaximumAgentMaxTotalTokens)
        {
            ValidationMessage = $"Agent token budget must be 0 (no limit) or between 1 and {AppSettingsDefaults.MaximumAgentMaxTotalTokens}.";
            return;
        }
        if (!int.TryParse(RequestRetriesText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var requestRetries)
            || requestRetries < AppSettingsDefaults.MinimumRequestRetries
            || requestRetries > AppSettingsDefaults.MaximumRequestRetries)
        {
            ValidationMessage = $"Request retries must be between {AppSettingsDefaults.MinimumRequestRetries} and {AppSettingsDefaults.MaximumRequestRetries}.";
            return;
        }
        if (!int.TryParse(ContextReferenceBudgetText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var contextBudget)
            || contextBudget < AppSettingsDefaults.MinimumContextReferenceBudgetCharacters
            || contextBudget > AppSettingsDefaults.MaximumContextReferenceBudgetCharacters)
        {
            ValidationMessage = $"Context reference budget must be between {AppSettingsDefaults.MinimumContextReferenceBudgetCharacters} and {AppSettingsDefaults.MaximumContextReferenceBudgetCharacters} characters.";
            return;
        }
        if (!int.TryParse(CompactionTriggerPercentText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var compactionTriggerPercent)
            || compactionTriggerPercent < AppSettingsDefaults.MinimumCompactionTriggerPercent
            || compactionTriggerPercent > AppSettingsDefaults.MaximumCompactionTriggerPercent)
        {
            ValidationMessage = $"Compaction trigger must be between {AppSettingsDefaults.MinimumCompactionTriggerPercent}% and {AppSettingsDefaults.MaximumCompactionTriggerPercent}% of the context window.";
            return;
        }
        if (!int.TryParse(CompactionTargetPercentText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var compactionTargetPercent)
            || compactionTargetPercent < AppSettingsDefaults.MinimumCompactionTargetPercent
            || compactionTargetPercent > AppSettingsDefaults.MaximumCompactionTargetPercent)
        {
            ValidationMessage = $"Compaction target must be between {AppSettingsDefaults.MinimumCompactionTargetPercent}% and {AppSettingsDefaults.MaximumCompactionTargetPercent}% of the context window.";
            return;
        }
        if (compactionTargetPercent >= compactionTriggerPercent)
        {
            ValidationMessage = "Compaction target must be lower than the compaction trigger.";
            return;
        }

        if (!TryParseToolRules(ToolRulesText, out var permissionRules, out var toolRuleError))
        {
            ValidationMessage = toolRuleError!;
            return;
        }

        var disabledTools = ParsePatternLines(DisabledToolsText);

        var allowedCommands = ParsePatternLines(AllowedCommandsText);
        var deniedCommands = ParsePatternLines(DeniedCommandsText);
        var protectedPaths = ParsePatternLines(ProtectedPathsText);
        var trustedWorkspacePaths = ParsePatternLines(TrustedWorkspacePathsText);

        var providerConfigurations = new List<ProviderConfiguration>();

        foreach (var editor in Providers)
        {
            if (!int.TryParse(
                    editor.TimeoutSecondsText.Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var timeoutSeconds))
            {
                editor.IsExpanded = true;
                ValidationMessage = $"Provider '{editor.DisplayName}': timeout must be a whole number of seconds.";
                return;
            }

            int? contextWindow = null;
            if (!string.IsNullOrWhiteSpace(editor.ContextWindowTokensText))
            {
                if (!int.TryParse(editor.ContextWindowTokensText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var capacity) || capacity <= 0)
                {
                    editor.IsExpanded = true;
                    ValidationMessage = $"Provider '{editor.DisplayName}': context capacity must be a positive whole number or blank.";
                    return;
                }
                contextWindow = capacity;
            }

            int? maxOutputTokens = null;
            if (!string.IsNullOrWhiteSpace(editor.MaxOutputTokensText))
            {
                if (!int.TryParse(editor.MaxOutputTokensText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxOutput) || maxOutput <= 0)
                {
                    editor.IsExpanded = true;
                    ValidationMessage = $"Provider '{editor.DisplayName}': max output tokens must be a positive whole number or blank.";
                    return;
                }
                maxOutputTokens = maxOutput;
            }

            var reasoningEffort = AppSettingsDefaults.NormalizeReasoningEffort(editor.ReasoningEffort);
            if (!AppSettingsDefaults.IsKnownReasoningEffort(reasoningEffort))
            {
                editor.IsExpanded = true;
                ValidationMessage = $"Provider '{editor.DisplayName}': reasoning effort must be blank, off, low, medium or high.";
                return;
            }

            var keepAlive = editor.KeepAlive.Trim();
            if (!AppSettingsValidator.IsValidKeepAlive(keepAlive))
            {
                editor.IsExpanded = true;
                ValidationMessage = $"Provider '{editor.DisplayName}': keep-alive must be a number with an optional unit (for example 30m or -1).";
                return;
            }

            // Explicitly changing a preset's enabled state opts that provider out of automatic management.
            var isAutoDetected = editor.IsAutoDetected && !editor.WillBecomeManual;
            var apiKey = editor.ApiKey.Trim();
            // Entering a key for the first time on a disabled provider turns it on, so saving a new key is enough to use it.
            var isEnabled = editor.IsEnabled || (string.IsNullOrEmpty(editor.OriginalApiKey) && apiKey.Length > 0);

            providerConfigurations.Add(new ProviderConfiguration
            {
                Id = editor.Id,
                DisplayName = editor.DisplayName.Trim(),
                Kind = editor.Kind,
                BaseUrl = editor.BaseUrl.Trim(),
                ApiKey = apiKey,
                IsEnabled = isEnabled,
                IsAutoDetected = isAutoDetected,
                TimeoutSeconds = timeoutSeconds,
                ContextWindowTokens = contextWindow,
                MaxOutputTokens = maxOutputTokens,
                ReasoningEffort = reasoningEffort,
                KeepAlive = keepAlive,
            });
        }

        // Built from the live snapshot inside the settings gate at save time (and once here for
        // validation), so concurrent saves cannot be lost by writing this stale snapshot back.
        var hiddenPresetIds = _hiddenPresetIds
            .Where(id => providerConfigurations.All(provider => !string.Equals(provider.Id, id, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AppSettings BuildUpdated(AppSettings current)
        {
            var selectedProviderId = current.SelectedProviderId;
            var selectedModelId = current.SelectedModelId;
            if (selectedProviderId is not null
                && providerConfigurations.All(provider => !string.Equals(provider.Id, selectedProviderId, StringComparison.OrdinalIgnoreCase)))
            {
                selectedProviderId = null;
                selectedModelId = null;
            }

            return current with
            {
                Providers = providerConfigurations,
                HiddenPresetIds = hiddenPresetIds,
                SelectedProviderId = selectedProviderId,
                SelectedModelId = selectedModelId,
                SystemPrompt = SystemPrompt.Trim(),
                Temperature = Math.Round(Temperature, 2),
                Theme = AppSettingsDefaults.NormalizeTheme(SelectedTheme),
                InterfaceFont = AppSettingsDefaults.NormalizeInterfaceFont(SelectedInterfaceFont),
                ConversationWidth = AppSettingsDefaults.NormalizeConversationWidth(SelectedConversationWidth),
                CompactConversation = CompactConversation,
                ShowDraftingGrid = ShowDraftingGrid,
                ChatBackgroundPattern = ChatBackgroundPattern,
                ReducedMotion = ReducedMotion,
                Language = AppSettingsDefaults.NormalizeLanguage(SelectedLanguage),
                TextSize = AppSettingsDefaults.NormalizeTextSize(SelectedTextSize),
                CodePreviewTheme = AppSettingsDefaults.NormalizeCodePreviewTheme(SelectedCodePreviewTheme),
                AgentMaxIterations = maxIterations,
                AgentMaxTotalTokens = maxTotalTokens,
                RequestRetries = requestRetries,
                ContextReferenceBudgetCharacters = contextBudget,
                FallbackProviderId = NullIfBlank(FallbackProviderId),
                FallbackModelId = NullIfBlank(FallbackModelId),
                AutoDetectLocalProviders = AutoDetectLocalProviders,
                SubagentsEnabled = SubagentsEnabled,
                SubagentConcurrency = subagentConcurrency,
                InternetAccessEnabled = InternetAccessEnabled,
                WebSearchProvider = AppSettingsDefaults.NormalizeWebSearchProvider(WebSearchProvider),
                SearchEndpoint = SearchEndpoint.Trim().TrimEnd('/'),
                AutoRouteModels = AutoRouteModels,
                McpEnabled = McpEnabled,
                McpServerUrl = NullIfBlank(McpServerUrl),
                McpAccessToken = McpAccessToken.Trim(),
                ToolPermissionRules = permissionRules,
                AllowedCommands = allowedCommands,
                DeniedCommands = deniedCommands,
                ProtectedPaths = protectedPaths,
                TrustedWorkspacePaths = trustedWorkspacePaths,
                AutoApproveSafeCommands = AutoApproveSafeCommands,
                LiteMode = LiteMode,
                DisabledTools = disabledTools,
                CompactionTriggerPercent = compactionTriggerPercent,
                CompactionTargetPercent = compactionTargetPercent,
                CompactionMicrocompactEnabled = CompactionMicrocompactEnabled,
                CompactionModelSummaries = CompactionModelSummaries,
                UtilityProviderId = NullIfBlank(UtilityProviderId),
                UtilityModelId = NullIfBlank(UtilityModelId),
            };
        }

        var updated = BuildUpdated(_settingsService.Current);
        var issues = AppSettingsValidator.Validate(updated);
        if (issues.Count > 0)
        {
            ValidationMessage = string.Join(" ", issues);
            return;
        }

        IsSaving = true;
        try
        {
            await _settingsService.SaveAsync(BuildUpdated);
            _themeService.Apply(updated);
            _localizationService.Apply(updated.Language);
            _logger.LogInformation("Settings saved by the user.");
            Saved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving settings failed.");
            ValidationMessage = $"Could not save settings: {ex.Message}";
        }
        finally
        {
            IsSaving = false;
        }
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FormatRule(ToolPermissionRule rule)
    {
        var action = rule.Action.ToString().ToLowerInvariant();
        var tool = string.IsNullOrWhiteSpace(rule.Tool) ? "*" : rule.Tool.Trim();
        var path = string.IsNullOrWhiteSpace(rule.PathPattern) ? string.Empty : " " + rule.PathPattern.Trim();
        return $"{action} {tool}{path}";
    }

    private static string JoinLines(IEnumerable<string> values) =>
        string.Join(Environment.NewLine, values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static string[] SplitContentLines(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static List<string> ParsePatternLines(string? text)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in SplitContentLines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (seen.Add(line))
            {
                result.Add(line);
            }
        }

        return result;
    }

    private static bool TryParseToolRules(string? text, out List<ToolPermissionRule> rules, out string? error)
    {
        rules = [];
        error = null;
        var lines = SplitContentLines(text);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is < 2 or > 3)
            {
                error = $"Tool rules line {index + 1}: use 'allow|ask|deny <tool> [path-glob]'.";
                return false;
            }

            ToolPermissionAction action;
            switch (parts[0].ToLowerInvariant())
            {
                case "allow":
                    action = ToolPermissionAction.Allow;
                    break;
                case "ask":
                    action = ToolPermissionAction.Ask;
                    break;
                case "deny":
                    action = ToolPermissionAction.Deny;
                    break;
                default:
                    error = $"Tool rules line {index + 1}: action must be allow, ask, or deny.";
                    return false;
            }

            var tool = parts[1];
            if (tool != "*" && !AppSettingsValidator.IsValidRuleToolName(tool))
            {
                error = $"Tool rules line {index + 1}: tool must be '*', a tool name, or an MCP tool name using letters, digits, '_' and '-'.";
                return false;
            }

            string? pathPattern = null;
            if (parts.Length == 3)
            {
                pathPattern = parts[2].Replace('\\', '/');
                if (!AppSettingsValidator.IsValidWorkspaceGlob(pathPattern))
                {
                    error = $"Tool rules line {index + 1}: path pattern must be a relative workspace glob (no rooted path, drive, ':', or '..' segment).";
                    return false;
                }
            }

            rules.Add(new ToolPermissionRule
            {
                Action = action,
                Tool = tool,
                PathPattern = pathPattern,
            });
        }

        return true;
    }

    private void HandleCommandError(Exception ex)
    {
        _logger.LogError(ex, "The settings command failed unexpectedly.");
        ValidationMessage = $"Unexpected error while saving settings: {ex.Message}";
        IsSaving = false;
    }
}

public sealed record WebSearchProviderOption(string Id, string Name);

public sealed record AppearanceOption(string Id, string Name);

public sealed record ProviderTemplateOption(
    string Key,
    string DisplayName,
    string ProviderName,
    string Description,
    string? PresetId,
    ProviderKind Kind,
    string DefaultBaseUrl,
    bool IsLocalPreset)
{
    public override string ToString() => DisplayName;
}
