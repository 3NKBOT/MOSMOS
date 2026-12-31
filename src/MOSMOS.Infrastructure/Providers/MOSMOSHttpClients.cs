namespace MOSMOS.Infrastructure.Providers;

/// <summary>Named HTTP clients registered by the infrastructure composition root.</summary>
public static class MOSMOSHttpClients
{
    /// <summary>Shared client for provider traffic. Its HttpClient.Timeout is infinite; each call enforces the provider's own timeout.</summary>
    public const string Provider = "MOSMOS.Providers";
}
