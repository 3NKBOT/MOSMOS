using MOSMOS.Core.Agents;
using MOSMOS.Core.Skills;
using Microsoft.Extensions.DependencyInjection;

namespace MOSMOS.Core.DependencyInjection;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers the provider-agnostic agent engine: planner, execution loop, and orchestrator.</summary>
    public static IServiceCollection AddMOSMOSAgent(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IAgentPlanner, DefaultAgentPlanner>();
        services.AddSingleton<SkillCatalog>();
        services.AddSingleton<AgentExecutionLoop>();
        services.AddSingleton<IAgent, AgentOrchestrator>();

        return services;
    }
}
