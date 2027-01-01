using MOSMOS.Core.Catalog;
using MOSMOS.Core.Exceptions;
using MOSMOS.Core.Services;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Core;

public sealed class ModelCatalogServiceTests
{
    [Fact]
    public async Task GetModelsAsync_AggregatesEnabledProvidersAndIsolatesFailures()
    {
        var defaults = AppSettingsDefaults.Create();
        var disabledProvider = defaults.Providers[0] with
        {
            Id = "disabled-ollama",
            DisplayName = "Disabled Ollama",
            IsEnabled = false,
        };
        var settings = defaults with
        {
            Providers = [defaults.Providers[0], defaults.Providers[1] with { IsEnabled = true }, disabledProvider],
        };

        var ollamaCalls = 0;
        var compatibleCalls = 0;

        var ollama = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            ModelsHandler = (_, _) =>
            {
                ollamaCalls++;
                return Task.FromResult<IReadOnlyList<ModelDescriptor>>(
                [
                    new ModelDescriptor("ignored", "ignored", "z-model", "z-model"),
                    new ModelDescriptor("ignored", "ignored", "a-model", "a-model"),
                    new ModelDescriptor("ignored", "ignored", " ", " "),
                ]);
            },
        };

        var compatible = new FakeChatProvider
        {
            Kind = ProviderKind.OpenAiCompatible,
            ModelsHandler = (_, _) =>
            {
                compatibleCalls++;
                return Task.FromException<IReadOnlyList<ModelDescriptor>>(new ProviderException("connection refused"));
            },
        };

        var service = new ModelCatalogService(
            new FakeSettingsService(settings),
            new ChatProviderRegistry([ollama, compatible]),
            NullLogger<ModelCatalogService>.Instance);

        var result = await service.GetModelsAsync();

        Assert.Equal(2, result.EnabledProviderCount);
        Assert.Equal(new[] { "a-model", "z-model" }, result.Models.Select(model => model.ModelId).ToArray());
        Assert.Equal("a-model · Ollama (local)", result.Models[0].DisplayName);
        Assert.Equal("ollama-local", result.Models[0].ProviderId);
        Assert.Equal("Ollama (local)", result.Models[0].ProviderName);
        Assert.Equal(1, ollamaCalls);
        Assert.Equal(1, compatibleCalls);

        var error = Assert.Single(result.Errors);
        Assert.Equal("openai-compatible", error.ProviderId);
        Assert.Equal("OpenAI-compatible", error.ProviderName);
        Assert.Contains("connection refused", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetModelsAsync_NoEnabledProviders_ReturnsEmptyWithoutCallingAdapters()
    {
        var defaults = AppSettingsDefaults.Create();
        var settings = defaults with
        {
            Providers =
            [
                defaults.Providers[0] with { IsEnabled = false },
                defaults.Providers[1] with { IsEnabled = false },
            ],
        };

        var calls = 0;
        var adapter = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            ModelsHandler = (_, _) =>
            {
                calls++;
                return Task.FromResult<IReadOnlyList<ModelDescriptor>>([]);
            },
        };

        var service = new ModelCatalogService(
            new FakeSettingsService(settings),
            new ChatProviderRegistry([adapter]),
            NullLogger<ModelCatalogService>.Instance);

        var result = await service.GetModelsAsync();

        Assert.Empty(result.Models);
        Assert.Empty(result.Errors);
        Assert.Equal(0, result.EnabledProviderCount);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task GetModelsAsync_PreservesDescriptorMetadataAndUpdatesCache()
    {
        var defaults = AppSettingsDefaults.Create();
        var settings = defaults with { Providers = [defaults.Providers[0]] };
        var adapter = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            ModelsHandler = (_, _) => Task.FromResult<IReadOnlyList<ModelDescriptor>>(
            [
                new ModelDescriptor("ignored", "ignored", "llava:13b", "llava:13b")
                {
                    ContextWindowTokens = 8192,
                    SupportsTools = true,
                    SupportsVision = true,
                },
            ]),
        };
        var cache = new ModelMetadataCache();
        var service = new ModelCatalogService(
            new FakeSettingsService(settings),
            new ChatProviderRegistry([adapter]),
            NullLogger<ModelCatalogService>.Instance,
            cache);

        var result = await service.GetModelsAsync();

        var model = Assert.Single(result.Models);
        Assert.Equal("llava:13b · Ollama (local)", model.DisplayName);
        Assert.Equal("ollama-local", model.ProviderId);
        Assert.Equal("Ollama (local)", model.ProviderName);
        Assert.Equal(8192, model.ContextWindowTokens);
        Assert.True(model.SupportsTools);
        Assert.True(model.SupportsVision);

        var cached = cache.Find("ollama-local", "llava:13b");
        Assert.NotNull(cached);
        Assert.Equal("llava:13b · Ollama (local)", cached!.DisplayName);
        Assert.Equal(8192, cached.ContextWindowTokens);
        Assert.True(cached.SupportsTools);
        Assert.True(cached.SupportsVision);
        Assert.Null(cache.Find("ollama-local", "missing"));
        Assert.Null(cache.Find("other-provider", "llava:13b"));
    }

    [Fact]
    public void ModelMetadataCache_UpdateReplacesOnlyThatProvidersEntries()
    {
        var cache = new ModelMetadataCache();
        cache.Update(
            "ollama-local",
            [
                new ModelDescriptor("ollama-local", "Ollama", "old", "old") { SupportsVision = false },
                new ModelDescriptor("ollama-local", "Ollama", "keep", "keep") { SupportsVision = true },
            ]);
        cache.Update(
            "anthropic",
            [new ModelDescriptor("anthropic", "Anthropic", "claude-sonnet-4-5", "claude-sonnet-4-5") { SupportsVision = true }]);

        cache.Update(
            "ollama-local",
            [new ModelDescriptor("ollama-local", "Ollama", "new-model", "new-model") { ContextWindowTokens = 4096 }]);

        Assert.Null(cache.Find("ollama-local", "old"));
        Assert.Null(cache.Find("ollama-local", "keep"));
        var newModel = cache.Find("ollama-local", "new-model");
        Assert.NotNull(newModel);
        Assert.Equal(4096, newModel!.ContextWindowTokens);
        Assert.NotNull(cache.Find("anthropic", "claude-sonnet-4-5"));
    }

    [Fact]
    public async Task GetModelsAsync_ExcludesTemporarilyUnresponsiveModels_AndRestoresAfterCooldown()
    {
        var defaults = AppSettingsDefaults.Create();
        var settings = defaults with { Providers = [defaults.Providers[0]] };
        var adapter = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            ModelsHandler = (_, _) => Task.FromResult<IReadOnlyList<ModelDescriptor>>(
            [
                new ModelDescriptor("ignored", "ignored", "slow-model", "slow-model"),
                new ModelDescriptor("ignored", "ignored", "limited-model", "limited-model"),
                new ModelDescriptor("ignored", "ignored", "fast-model", "fast-model"),
            ]),
        };
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var tracker = new ModelCooldownTracker(() => now);
        tracker.ReportCooldown("ollama-local", "slow-model", TimeSpan.FromMinutes(10), ModelCooldownReason.Unresponsive);
        tracker.ReportCooldown("ollama-local", "limited-model", TimeSpan.FromMinutes(10), ModelCooldownReason.RateLimit);
        var cache = new ModelMetadataCache();
        var service = new ModelCatalogService(
            new FakeSettingsService(settings),
            new ChatProviderRegistry([adapter]),
            NullLogger<ModelCatalogService>.Instance,
            cache,
            tracker);

        var result = await service.GetModelsAsync();

        Assert.Equal(new[] { "fast-model", "limited-model" }, result.Models.Select(model => model.ModelId).ToArray());
        Assert.NotNull(cache.Find("ollama-local", "slow-model"));

        now = now.AddMinutes(11);
        var restored = await service.GetModelsAsync();

        Assert.Equal(new[] { "fast-model", "limited-model", "slow-model" }, restored.Models.Select(model => model.ModelId).ToArray());
    }

    [Fact]
    public async Task GetModelsAsync_Cancellation_IsRethrownInsteadOfBecomingAProviderError()
    {
        var settings = AppSettingsDefaults.Create();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var adapter = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            ModelsHandler = (_, token) => Task.FromCanceled<IReadOnlyList<ModelDescriptor>>(token),
        };

        var service = new ModelCatalogService(
            new FakeSettingsService(settings),
            new ChatProviderRegistry([adapter]),
            NullLogger<ModelCatalogService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetModelsAsync(cts.Token));
    }
}
