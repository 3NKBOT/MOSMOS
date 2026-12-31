using MOSMOS.Core.Abstractions;

namespace MOSMOS.Infrastructure.Configuration;

/// <summary>Resolves the per-user locations MOSMOS owns. No project or workspace files live under this root.</summary>
public sealed class MOSMOSPaths : IApplicationDataPaths
{
    public MOSMOSPaths(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("A root directory is required.", nameof(rootDirectory));
        }

        RootDirectory = Path.GetFullPath(rootDirectory);
        SettingsFile = Path.Combine(RootDirectory, "settings.json");
        ApiKeysFile = Path.Combine(RootDirectory, "apikeys.json");
        LogsDirectory = Path.Combine(RootDirectory, "logs");
        GeneralWorkspaceDirectory = Path.Combine(RootDirectory, "general-workspace");
    }

    public string RootDirectory { get; }

    public string SettingsFile { get; }

    /// <summary>DPAPI-protected provider API keys (never plaintext). Separate from settings.json.</summary>
    public string ApiKeysFile { get; }

    public string LogsDirectory { get; }

    /// <summary>Internal scratch workspace used by general chats that have no project folder connected.</summary>
    public string GeneralWorkspaceDirectory { get; }

    public static MOSMOSPaths CreateDefault()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            throw new InvalidOperationException("The local application data folder could not be resolved.");
        }

        var root = Path.Combine(localAppData, "MOSMOS");
        MigrateLegacyData(Path.Combine(localAppData, "ForgeCode"), root);
        return new MOSMOSPaths(root);
    }

    private static void MigrateLegacyData(string legacyRoot, string newRoot)
    {
        if (!Directory.Exists(legacyRoot))
        {
            return;
        }

        foreach (var source in Directory.EnumerateFiles(legacyRoot, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(legacyRoot, source);
            var destination = Path.Combine(newRoot, relativePath);
            if (File.Exists(destination))
            {
                continue;
            }

            var destinationDirectory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(destinationDirectory))
            {
                Directory.CreateDirectory(destinationDirectory);
            }

            File.Copy(source, destination, overwrite: false);
        }
    }

    public string GetLogFilePath(DateTimeOffset timestamp) =>
        Path.Combine(LogsDirectory, $"mosmos-{timestamp:yyyyMMdd}.log");
}
