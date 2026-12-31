using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

public enum AgentTaskKind
{
    General,
    Coding,
    Planning,
    Review,
    QuickLookup,
}

public sealed record ModelRoutingRequest
{
    public AgentTaskKind TaskKind { get; init; } = AgentTaskKind.General;
    public required IReadOnlyList<ModelDescriptor> AvailableModels { get; init; }
    public required string DefaultProviderId { get; init; }
    public required string DefaultModelId { get; init; }
}

public sealed record ModelRoutingDecision(string ProviderId, string ModelId, string Reason);

public interface IModelRouter
{
    ModelRoutingDecision Route(ModelRoutingRequest request);
}

/// <summary>
/// Deterministic rule-based model router that selects fast models for quick lookups
/// and coding/reasoning models for implementation tasks, falling back to the user's default.
/// </summary>
public sealed class RuleBasedModelRouter : IModelRouter
{
    private static readonly string[] FastHints = ["mini", "flash", "lite", "small", "haiku", "7b", "8b"];
    private static readonly string[] CodingHints = ["coder", "codellama", "deepseek", "qwen", "sonnet", "opus", "gpt-4", "o1", "o3", "pro"];

    public ModelRoutingDecision Route(ModelRoutingRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.AvailableModels.Count == 0)
        {
            return new ModelRoutingDecision(request.DefaultProviderId, request.DefaultModelId, "No available models; using default.");
        }

        if (request.TaskKind == AgentTaskKind.QuickLookup)
        {
            var fast = request.AvailableModels.FirstOrDefault(m =>
                FastHints.Any(h => m.ModelId.Contains(h, StringComparison.OrdinalIgnoreCase)));
            if (fast is not null)
            {
                return new ModelRoutingDecision(fast.ProviderId, fast.ModelId, $"Selected fast model '{fast.ModelId}' for quick lookup.");
            }
        }

        if (request.TaskKind is AgentTaskKind.Coding or AgentTaskKind.Planning or AgentTaskKind.Review)
        {
            var coding = request.AvailableModels.FirstOrDefault(m =>
                CodingHints.Any(h => m.ModelId.Contains(h, StringComparison.OrdinalIgnoreCase)));
            if (coding is not null)
            {
                return new ModelRoutingDecision(coding.ProviderId, coding.ModelId, $"Selected '{coding.ModelId}' for {request.TaskKind}.");
            }
        }

        return new ModelRoutingDecision(request.DefaultProviderId, request.DefaultModelId, "Using configured default model.");
    }
}
