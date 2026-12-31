using MOSMOS.Models;

namespace MOSMOS.Core.Catalog;

/// <summary>A provider that could not be queried during model discovery.</summary>
public sealed record ProviderCatalogError(string ProviderId, string ProviderName, string Message);

/// <summary>Result of one model-discovery pass. Partial success is expected: one provider may be offline.</summary>
public sealed record ModelCatalogResult(
    IReadOnlyList<ModelDescriptor> Models,
    IReadOnlyList<ProviderCatalogError> Errors,
    int EnabledProviderCount);
