using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Catalog;
using MOSMOS.Core.Mcp;
using MOSMOS.Core.Services;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Infrastructure.Mcp;
using MOSMOS.Infrastructure.Processes;
using MOSMOS.Infrastructure.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace MOSMOS.Infrastructure.DependencyInjection;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers settings persistence, both protocol adapters, model discovery, streaming chat, and the named HTTP
    /// client used for provider traffic. Logging and options binding are configured by the host.
    /// </summary>
    public static IServiceCollection AddMOSMOSServices(this IServiceCollection services, MOSMOSPaths paths)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(paths);

        services.AddSingleton(paths);
        services.AddSingleton<IApplicationDataPaths>(provider => provider.GetRequiredService<MOSMOSPaths>());
        services.AddSingleton<IApiKeySecretProtector, DpapiApiKeyProtector>();
        services.AddSingleton<ApiKeySecretStore>();
        services.AddSingleton<ISettingsService, JsonSettingsService>();

        services.AddSingleton<IChatProvider, OllamaChatProvider>();
        services.AddSingleton<IChatProvider, OpenAiCompatibleChatProvider>();
        services.AddSingleton<IChatProvider, AnthropicChatProvider>();
        services.AddSingleton<IChatProvider, GeminiChatProvider>();
        services.AddSingleton<IChatProviderRegistry, ChatProviderRegistry>();
        services.AddSingleton<ILocalProviderDetector, LocalProviderDetector>();
        services.AddSingleton<IModelMetadataCache, ModelMetadataCache>();
        services.AddSingleton<IModelCatalogService, ModelCatalogService>();
        services.AddSingleton<IModelCooldownTracker, ModelCooldownTracker>();
        services.AddSingleton<IChatService, ChatService>();
        services.AddSingleton<IMcpClient, HttpMcpClient>();
        services.AddSingleton<IProcessRunner, ProcessRunner>();

        services.AddHttpClient(MOSMOSHttpClients.Provider, client =>
        {
            // Provider calls use their own linked timeout token so a slow stream reports a clear timeout error.
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MOSMOS/0.1");
        });

        return services;
    }
}
