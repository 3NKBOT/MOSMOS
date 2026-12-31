using MOSMOS.Desktop.Services;

namespace MOSMOS.Desktop.Tests;

public sealed class LocalizationServiceTests
{
    [Theory]
    [InlineData(null, "en")]
    [InlineData("", "en")]
    [InlineData("english", "en")]
    [InlineData("FR", "fr")]
    [InlineData(" ar ", "ar")]
    [InlineData("unknown-language", "en")]
    public void Apply_NormalizesLanguage_AndFallsBackToDefault(string? requested, string expected)
    {
        var service = new LocalizationService();

        service.Apply(requested);

        Assert.Equal(expected, service.CurrentLanguage);
        Assert.Equal(expected, LocalizationService.ActiveLanguage);
    }

    [Fact]
    public void Apply_RaisesLanguageChanged_OnlyWhenLanguageChanges()
    {
        var service = new LocalizationService();
        var changes = 0;
        service.LanguageChanged += (_, _) => changes++;

        service.Apply("fr");
        service.Apply("FR");
        service.Apply("ar");

        Assert.Equal(2, changes);
    }

    [Fact]
    public void Get_ReturnsCatalogValue_ForAppliedLanguage()
    {
        var service = new LocalizationService();
        service.Apply("en");

        var english = service.Get("Loc.Chat.TodoList");
        service.Apply("fr");
        var french = service.Get("Loc.Chat.TodoList");

        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.False(string.IsNullOrWhiteSpace(french));
        Assert.NotEqual(english, french);
    }
}
