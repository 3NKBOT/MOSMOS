using MOSMOS.Models;

namespace MOSMOS.Core.Catalog;

/// <summary>Caches the most recently discovered model descriptors so chat requests can consult model capabilities.</summary>
public interface IModelMetadataCache
{
    ModelDescriptor? Find(string providerId, string modelId);

    void Update(string providerId, IReadOnlyList<ModelDescriptor> models);
}

public sealed class ModelMetadataCache : IModelMetadataCache
{
    private readonly object _gate = new();
    private Dictionary<string, ModelDescriptor> _snapshot = new(StringComparer.OrdinalIgnoreCase);

    public ModelDescriptor? Find(string providerId, string modelId)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        return _snapshot.TryGetValue(Key(providerId, modelId), out var descriptor) ? descriptor : null;
    }

    public void Update(string providerId, IReadOnlyList<ModelDescriptor> models)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        lock (_gate)
        {
            var next = new Dictionary<string, ModelDescriptor>(_snapshot, StringComparer.OrdinalIgnoreCase);
            foreach (var existing in next.Keys.Where(key => key.StartsWith(providerId + "\u001f", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                next.Remove(existing);
            }

            foreach (var model in models)
            {
                if (!string.IsNullOrWhiteSpace(model.ModelId))
                {
                    next[Key(providerId, model.ModelId)] = model;
                }
            }

            _snapshot = next;
        }
    }

    private static string Key(string providerId, string modelId) => $"{providerId.Trim()}\u001f{modelId.Trim()}";
}
