using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MOSMOS.Core.Localization;
using MOSMOS.Core.Validation;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Models;
using Xunit;

namespace MOSMOS.Tests.Models;

public sealed class LocalizationAndAppearanceSettingsTests
{
    [Fact]
    public void UiTextCatalog_AllLanguagesHaveCompleteNonEmptyTranslations()
    {
        Assert.NotEmpty(UiTextCatalog.Keys);

        foreach (var language in new[] { "en", "fr", "ar" })
        {
            var snapshot = UiTextCatalog.SnapshotForLanguage(language);
            Assert.Equal(UiTextCatalog.Keys.Count, snapshot.Count);
            foreach (var key in UiTextCatalog.Keys)
            {
                Assert.True(snapshot.ContainsKey(key), $"{language} missing {key}");
                Assert.False(string.IsNullOrWhiteSpace(snapshot[key]), $"{language} empty value for {key}");
            }
        }
    }

    [Theory]
    [InlineData("en", "Settings", "New chat")]
    [InlineData("fr", "Paramètres", "Nouveau chat")]
    [InlineData("ar", "الإعدادات", "محادثة جديدة")]
    public void UiTextCatalog_ReturnsLocalizedStrings(string language, string settings, string newChat)
    {
        Assert.Equal(settings, UiTextCatalog.Get(language, "Loc.Main.Settings"));
        Assert.Equal(newChat, UiTextCatalog.Get(language, "Loc.Main.NewChat"));
    }

    [Fact]
    public void UiTextCatalog_NormalizesLanguageAliasesAndFallsBackCleanly()
    {
        Assert.Equal(UiTextCatalog.Get("fr", "Loc.Main.Settings"), UiTextCatalog.Get(" FRANCE ", "Loc.Main.Settings"));
        Assert.Equal(UiTextCatalog.Get("ar", "Loc.Main.Settings"), UiTextCatalog.Get("Arabic", "Loc.Main.Settings"));
        Assert.Equal("Loc.Does.Not.Exist", UiTextCatalog.Get("fr", "Loc.Does.Not.Exist"));
    }

    [Theory]
    [InlineData(null, "en")]
    [InlineData("", "en")]
    [InlineData(" France ", "fr")]
    [InlineData("french", "fr")]
    [InlineData("FR", "fr")]
    [InlineData("AR", "ar")]
    [InlineData("english", "en")]
    [InlineData("KLINGON", "klingon")]
    public void NormalizeLanguage_HandlesAliasesAndFallback(string? input, string expected)
    {
        Assert.Equal(expected, AppSettingsDefaults.NormalizeLanguage(input));
    }

    [Fact]
    public void UnknownLanguage_IsUnknownAndFallsBackToEnglishStrings()
    {
        Assert.False(AppSettingsDefaults.IsKnownLanguage("klingon"));
        Assert.Equal("Settings", UiTextCatalog.Get("klingon", "Loc.Main.Settings"));
    }

    [Fact]
    public void TextSizeAndCodePreviewTheme_NormalizeKnownValuesAndRejectUnknown()
    {
        Assert.Equal("large", AppSettingsDefaults.NormalizeTextSize(" Large "));
        Assert.Equal("small", AppSettingsDefaults.NormalizeTextSize("small"));
        Assert.False(AppSettingsDefaults.IsKnownTextSize("huge"));
        Assert.True(AppSettingsDefaults.IsKnownTextSize("xlarge"));

        Assert.Equal("monokai", AppSettingsDefaults.NormalizeCodePreviewTheme(" Monokai "));
        Assert.Equal("dracula", AppSettingsDefaults.NormalizeCodePreviewTheme("dracula"));
        Assert.Equal("github-light", AppSettingsDefaults.NormalizeCodePreviewTheme("github-light"));
        Assert.False(AppSettingsDefaults.IsKnownCodePreviewTheme("neon"));
        Assert.True(AppSettingsDefaults.IsKnownCodePreviewTheme("auto"));
    }

    [Fact]
    public void Validator_AcceptsDefaultsAndRejectsInvalidLanguageTextSizeAndCodeTheme()
    {
        var defaults = AppSettingsDefaults.Create();
        Assert.DoesNotContain(AppSettingsValidator.Validate(defaults), issue => issue.Contains("Language") || issue.Contains("Text size") || issue.Contains("Code preview theme"));

        Assert.Contains(AppSettingsValidator.Validate(defaults with { Language = "es" }), issue => issue.Contains("Language must be one of"));
        Assert.Contains(AppSettingsValidator.Validate(defaults with { TextSize = "giant" }), issue => issue.Contains("Text size must be one of"));
        Assert.Contains(AppSettingsValidator.Validate(defaults with { CodePreviewTheme = "neon" }), issue => issue.Contains("Code preview theme must be one of"));

        var localized = defaults with { Language = "ar", TextSize = "xlarge", CodePreviewTheme = "one-dark" };
        Assert.DoesNotContain(AppSettingsValidator.Validate(localized), issue => issue.Contains("Language") || issue.Contains("Text size") || issue.Contains("Code preview theme"));
    }

    [Fact]
    public async Task JsonSettingsService_SaveAndReload_RoundTripsLanguageTextSizeAndCodeTheme()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var options = Options.Create(new MOSMOSOptions { Settings = AppSettingsDefaults.Create() });
        var service = new JsonSettingsService(paths, options, NullLogger<JsonSettingsService>.Instance);
        await service.InitializeAsync();

        await service.SaveAsync(service.Current with
        {
            Language = " France ",
            TextSize = " Large ",
            CodePreviewTheme = " Monokai "
        });

        var rawJson = await File.ReadAllTextAsync(paths.SettingsFile);
        Assert.Contains("\"language\": \"fr\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"textSize\": \"large\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"codePreviewTheme\": \"monokai\"", rawJson, StringComparison.Ordinal);

        var reloaded = new JsonSettingsService(paths, options, NullLogger<JsonSettingsService>.Instance);
        await reloaded.InitializeAsync();
        Assert.Null(reloaded.LastLoadWarning);
        Assert.Equal("fr", reloaded.Current.Language);
        Assert.Equal("large", reloaded.Current.TextSize);
        Assert.Equal("monokai", reloaded.Current.CodePreviewTheme);
    }
}
