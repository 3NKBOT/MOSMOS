using MOSMOS.Core.Catalog;

namespace MOSMOS.Core.Abstractions;

/// <summary>Discovers models from every enabled provider without letting one failed provider hide the others.</summary>
public interface IModelCatalogService
{
    Task<ModelCatalogResult> GetModelsAsync(CancellationToken cancellationToken = default);
}
