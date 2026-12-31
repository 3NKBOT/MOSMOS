using Microsoft.Extensions.DependencyInjection;

namespace MOSMOS.Context;

public static class ContextServiceCollectionExtensions
{
    public static IServiceCollection AddMOSMOSContext(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<WorkspaceCodeIndex>();
        services.AddSingleton<IWorkspaceCodeIndex>(provider => provider.GetRequiredService<WorkspaceCodeIndex>());
        services.AddSingleton<ICSharpCodeIntelligence>(provider => provider.GetRequiredService<WorkspaceCodeIndex>());
        services.AddSingleton<WorkspaceInstructionsService>();
        return services;
    }
}
