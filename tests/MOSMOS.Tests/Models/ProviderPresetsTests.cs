using MOSMOS.Core.Services;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Models;

public sealed class ProviderPresetsTests
{
    private static readonly string[] ExpectedCloudProviderIds =
    [
        "openai", "anthropic", "google-gemini", "xai", "openrouter", "groq",
        "deepseek", "mistral", "together", "fireworks", "cerebras",
    ];

    [Fact]
    public void CloudProviderPresets_ContainsWellKnownProvidersWithValidUrls()
    {
        foreach (var expected in ExpectedCloudProviderIds)
        {
            var preset = CloudProviderPresets.Find(expected);
            Assert.NotNull(preset);
            Assert.Equal(expected, preset!.Id);
            Assert.False(string.IsNullOrWhiteSpace(preset.DisplayName));
            Assert.True(Uri.TryCreate(preset.DefaultBaseUrl, UriKind.Absolute, out var uri));
            Assert.True(uri!.Scheme is "http" or "https");
            Assert.True(preset.Kind is ProviderKind.OpenAiCompatible or ProviderKind.Anthropic or ProviderKind.Gemini);
            Assert.Contains(preset.Kind, new[] { ProviderKind.OpenAiCompatible, ProviderKind.Anthropic, ProviderKind.Gemini });
        }
    }

    [Fact]
    public void CloudProviderPresets_IdsAreUniqueAndCoverRequiredProtocols()
    {
        Assert.Equal(ExpectedCloudProviderIds.Length, CloudProviderPresets.All.Count);
        Assert.Equal(
            CloudProviderPresets.All.Count,
            CloudProviderPresets.All.Select(preset => preset.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(CloudProviderPresets.All, preset => preset.Kind == ProviderKind.OpenAiCompatible);
        Assert.Contains(CloudProviderPresets.All, preset => preset.Kind == ProviderKind.Anthropic);
        Assert.Contains(CloudProviderPresets.All, preset => preset.Kind == ProviderKind.Gemini);
    }

    [Fact]
    public void CloudProviderPresets_CreateConfiguration_StartsDisabledWithoutApiKey()
    {
        var preset = CloudProviderPresets.Find(CloudProviderPresets.OpenAiId)!;

        var configuration = CloudProviderPresets.CreateConfiguration(preset);

        Assert.Equal("openai", configuration.Id);
        Assert.Equal("OpenAI", configuration.DisplayName);
        Assert.Equal(ProviderKind.OpenAiCompatible, configuration.Kind);
        Assert.Equal("https://api.openai.com/v1", configuration.BaseUrl);
        Assert.Equal(string.Empty, configuration.ApiKey);
        Assert.False(configuration.IsEnabled);
        Assert.False(configuration.IsAutoDetected);
        Assert.Equal(120, configuration.TimeoutSeconds);
    }

    [Fact]
    public async Task LocalProviderDetector_DoesNotReAddHiddenPresetEvenWhenDetected()
    {
        var settings = AppSettingsDefaults.Create() with
        {
            Providers = [AppSettingsDefaults.Create().Providers[1]],
            HiddenPresetIds = ["ollama-local"],
        };
        var settingsService = new FakeSettingsService(settings);
        var registry = new ChatProviderRegistry(
        [
            new FakeChatProvider
            {
                Kind = ProviderKind.Ollama,
                ModelsHandler = (_, _) => Task.FromResult<IReadOnlyList<ModelDescriptor>>(
                    [new ModelDescriptor("ollama-local", "Ollama (local)", "llama3", "Llama 3")]),
            },
        ]);
        var detector = new LocalProviderDetector(
            settingsService,
            registry,
            NullLogger<LocalProviderDetector>.Instance);

        await detector.ScanAsync(applyChanges: true);

        Assert.DoesNotContain(settingsService.Current.Providers, provider => provider.Id == "ollama-local");
    }

    [Fact]
    public async Task LocalProviderDetector_AddsDetectedPresetWhenNotHidden()
    {
        var settings = AppSettingsDefaults.Create() with
        {
            Providers = [AppSettingsDefaults.Create().Providers[1]],
        };
        var settingsService = new FakeSettingsService(settings);
        var registry = new ChatProviderRegistry(
        [
            new FakeChatProvider
            {
                Kind = ProviderKind.Ollama,
                ModelsHandler = (_, _) => Task.FromResult<IReadOnlyList<ModelDescriptor>>(
                    [new ModelDescriptor("ollama-local", "Ollama (local)", "llama3", "Llama 3")]),
            },
        ]);
        var detector = new LocalProviderDetector(
            settingsService,
            registry,
            NullLogger<LocalProviderDetector>.Instance);

        await detector.ScanAsync(applyChanges: true);

        var added = Assert.Single(settingsService.Current.Providers, provider => provider.Id == "ollama-local");
        Assert.True(added.IsEnabled);
        Assert.True(added.IsAutoDetected);
    }
}
