using Microsoft.Extensions.DependencyInjection;

namespace MOSMOS.Memory;

public static class MemoryServiceCollectionExtensions
{
    public static IServiceCollection AddMOSMOSMemory(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IProjectMemoryStore, JsonProjectMemoryStore>();
        return services;
    }
}
