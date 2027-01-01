using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Catalog;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Core.Services;

/// <summary>Queries every enabled provider in parallel and aggregates models and per-provider failures.</summary>
public sealed class ModelCatalogService : IModelCatalogService
{
    private readonly ISettingsService _settingsService;
    private readonly IChatProviderRegistry _providerRegistry;
    private readonly ILogger<ModelCatalogService> _logger;
    private readonly IModelMetadataCache? _metadataCache;
    private readonly IModelCooldownTracker? _cooldownTracker;

    public ModelCatalogService(
        ISettingsService settingsService,
        IChatProviderRegistry providerRegistry,
        ILogger<ModelCatalogService> logger,
        IModelMetadataCache? metadataCache = null,
        IModelCooldownTracker? cooldownTracker = null)
    {
        _settingsService = settingsService;
        _providerRegistry = providerRegistry;
        _logger = logger;
        _metadataCache = metadataCache;
        _cooldownTracker = cooldownTracker;
    }

    public async Task<ModelCatalogResult> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        var enabledProviders = _settingsService.Current.Providers
            .Where(provider => provider.IsEnabled)
            .ToList();

        if (enabledProviders.Count == 0)
        {
            return new ModelCatalogResult([], [], 0);
        }

        var tasks = enabledProviders
            .Select(provider => LoadProviderAsync(provider, cancellationToken))
            .ToArray();

        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        var models = new List<ModelDescriptor>();
        var errors = new List<ProviderCatalogError>();

        foreach (var outcome in outcomes)
        {
            if (outcome.Error is not null)
            {
                errors.Add(outcome.Error);
            }
            else
            {
                models.AddRange(outcome.Models);
            }
        }

        _logger.LogInformation(
            "Model discovery finished: {ModelCount} model(s) from {ProviderCount} enabled provider(s), {ErrorCount} provider error(s).",
            models.Count,
            enabledProviders.Count,
            errors.Count);

        return new ModelCatalogResult(models, errors, enabledProviders.Count);
    }

    private async Task<ProviderOutcome> LoadProviderAsync(ProviderConfiguration provider, CancellationToken cancellationToken)
    {
        try
        {
            var adapter = _providerRegistry.Resolve(provider.Kind);
            var discovered = await adapter.GetModelsAsync(provider, cancellationToken).ConfigureAwait(false);
            if (discovered is null)
            {
                throw new InvalidOperationException($"{provider.DisplayName} returned an empty model-list result.");
            }

            var models = discovered
                .Where(model => !string.IsNullOrWhiteSpace(model.ModelId))
                .Select(model => model with
                {
                    ProviderId = provider.Id,
                    ProviderName = provider.DisplayName,
                    DisplayName = $"{model.ModelId} · {provider.DisplayName}",
                })
                .DistinctBy(model => model.ModelId, StringComparer.OrdinalIgnoreCase)
                .OrderBy(model => model.ModelId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // OpenRouter lists models from many providers; only surface the free ones (zero prompt
            // and completion pricing) so the model picker shows free models when an OpenRouter key is configured.
            // Detect OpenRouter either by preset id ("openrouter") or by base URL containing openrouter.ai,
            // since a user may add it as a custom OpenAI-compatible provider with a different id.
            var isOpenRouter =
                string.Equals(provider.Id, CloudProviderPresets.OpenRouterId, StringComparison.OrdinalIgnoreCase)
                || (provider.BaseUrl?.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase) ?? false);

            if (isOpenRouter)
            {
                models = models.Where(model => model.IsFree == true).ToList();
            }

            _metadataCache?.Update(provider.Id, models);

            // Temporarily hide models that timed out before emitting tokens so the picker does not keep
            // offering them; they return automatically when the in-memory cooldown expires.
            if (_cooldownTracker is not null)
            {
                var unresponsive = models
                    .Where(model => _cooldownTracker.GetCooldown(provider.Id, model.ModelId) is
                    {
                        Reason: ModelCooldownReason.Unresponsive,
                    })
                    .ToList();
                if (unresponsive.Count > 0)
                {
                    _logger.LogInformation(
                        "Model discovery excluded {Count} temporarily unresponsive model(s) from provider {ProviderId}: {Models}.",
                        unresponsive.Count,
                        provider.Id,
                        string.Join(", ", unresponsive.Select(model => model.ModelId)));
                    var excluded = unresponsive
                        .Select(model => model.ModelId)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    models = models.Where(model => !excluded.Contains(model.ModelId)).ToList();
                }
            }

            return ProviderOutcome.Success(models);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Model discovery failed for provider {ProviderId} ({Kind}) at {BaseUrl}.",
                provider.Id,
                provider.Kind,
                provider.BaseUrl);

            return ProviderOutcome.Failure(new ProviderCatalogError(provider.Id, provider.DisplayName, ex.Message));
        }
    }

    private sealed record ProviderOutcome(IReadOnlyList<ModelDescriptor> Models, ProviderCatalogError? Error)
    {
        public static ProviderOutcome Success(IReadOnlyList<ModelDescriptor> models) => new(models, null);

        public static ProviderOutcome Failure(ProviderCatalogError error) => new([], error);
    }
}
