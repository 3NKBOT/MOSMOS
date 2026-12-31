using System.Windows;
using MOSMOS.Core.Localization;
using MOSMOS.Models;

namespace MOSMOS.Desktop.Services;

/// <summary>Pushes localized strings into application resources for live DynamicResource updates. Layout stays left-to-right; Arabic text direction is right-to-left.</summary>
public sealed class LocalizationService
{
    public string CurrentLanguage { get; private set; } = AppSettingsDefaults.DefaultLanguage;

    public static string ActiveLanguage { get; private set; } = AppSettingsDefaults.DefaultLanguage;

    public event EventHandler? LanguageChanged;

    private ResourceDictionary? _stringsDictionary;
    private bool _applied;

    public void Apply(string? language)
    {
        var normalized = AppSettingsDefaults.IsKnownLanguage(language) ? AppSettingsDefaults.NormalizeLanguage(language) : AppSettingsDefaults.DefaultLanguage;
        if (_applied && string.Equals(CurrentLanguage, normalized, StringComparison.Ordinal))
        {
            return;
        }

        CurrentLanguage = normalized;
        ActiveLanguage = normalized;

        if (Application.Current is { } app)
        {
            var nextStrings = new ResourceDictionary();
            foreach (var (key, value) in UiTextCatalog.SnapshotForLanguage(CurrentLanguage))
            {
                nextStrings[key] = value;
            }

            if (_stringsDictionary is null || !app.Resources.MergedDictionaries.Contains(_stringsDictionary))
            {
                app.Resources.MergedDictionaries.Add(nextStrings);
            }
            else
            {
                var index = app.Resources.MergedDictionaries.IndexOf(_stringsDictionary);
                app.Resources.MergedDictionaries[index] = nextStrings;
            }

            _stringsDictionary = nextStrings;

            if (!Equals(app.Resources["AppFlowDirection"], FlowDirection.LeftToRight))
            {
                app.Resources["AppFlowDirection"] = FlowDirection.LeftToRight;
            }

            var textFlow = CurrentLanguage == "ar" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            if (!Equals(app.Resources["TextFlowDirection"], textFlow))
            {
                app.Resources["TextFlowDirection"] = textFlow;
            }
        }

        _applied = true;
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public string Get(string key) => UiTextCatalog.Get(CurrentLanguage, key);
}
