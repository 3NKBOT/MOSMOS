using System.Net;
using System.Text;
using System.Text.Json;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Infrastructure.DependencyInjection;
using MOSMOS.Infrastructure.Logging;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Services;
using MOSMOS.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MOSMOS.Tests.Infrastructure;

public sealed class JsonSettingsServiceTests
{
    [Fact]
    public async Task InitializeAsync_WithoutSettingsFile_UsesDefaultsAndDoesNotCreateFile()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var service = CreateService(paths);

        await service.InitializeAsync();

        Assert.Equal("ollama-local", service.Current.SelectedProviderId);
        Assert.Equal(4, service.Current.Providers.Count);
        Assert.Equal(new[] { "ollama-local", "openai-compatible", "anthropic", "google-gemini" }, service.Current.Providers.Select(provider => provider.Id).ToArray());
        Assert.Equal(
            new[] { ProviderKind.Ollama, ProviderKind.OpenAiCompatible, ProviderKind.Anthropic, ProviderKind.Gemini },
            service.Current.Providers.Select(provider => provider.Kind).ToArray());
        Assert.False(service.Current.Providers[2].IsEnabled);
        Assert.False(service.Current.Providers[3].IsEnabled);
        Assert.Equal(AppSettingsDefaults.DefaultRequestRetries, service.Current.RequestRetries);
        Assert.Equal(AppSettingsDefaults.DefaultContextReferenceBudgetCharacters, service.Current.ContextReferenceBudgetCharacters);
        Assert.Null(service.Current.FallbackProviderId);
        Assert.Null(service.Current.FallbackModelId);
        Assert.Null(service.Current.SelectedModelId);
        Assert.True(service.Current.InternetAccessEnabled);
        Assert.Equal("duckduckgo", service.Current.WebSearchProvider);
        Assert.Equal("http://localhost:8080", service.Current.SearchEndpoint);
        Assert.Null(service.LastLoadWarning);
        Assert.False(File.Exists(paths.SettingsFile));
    }

    [Fact]
    public async Task InitializeAsync_LegacySettingsWithoutWebSearchProvider_UsesDuckDuckGoDefault()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        Directory.CreateDirectory(paths.RootDirectory);
        const string legacy = """
            {
              "providers": [
                { "id": "ollama-local", "displayName": "Ollama (local)", "kind": "Ollama", "baseUrl": "http://localhost:11434", "isEnabled": true, "timeoutSeconds": 30 },
                { "id": "openai-compatible", "displayName": "OpenAI-compatible", "kind": "OpenAiCompatible", "baseUrl": "https://api.openai.com/v1", "isEnabled": false, "timeoutSeconds": 60 },
                { "id": "anthropic", "displayName": "Anthropic", "kind": "Anthropic", "baseUrl": "https://api.anthropic.com/v1", "isEnabled": false, "timeoutSeconds": 90 },
                { "id": "google-gemini", "displayName": "Google Gemini", "kind": "Gemini", "baseUrl": "https://generativelanguage.googleapis.com/v1beta", "isEnabled": false, "timeoutSeconds": 90 }
              ],
              "selectedProviderId": "ollama-local",
              "searchEndpoint": "http://localhost:8080"
            }
            """;
        await File.WriteAllTextAsync(paths.SettingsFile, legacy);

        var service = CreateService(paths);
        await service.InitializeAsync();

        Assert.Null(service.LastLoadWarning);
        Assert.True(service.Current.InternetAccessEnabled);
        Assert.Equal("duckduckgo", service.Current.WebSearchProvider);
        Assert.Equal("http://localhost:8080", service.Current.SearchEndpoint);
    }

    [Fact]
    public async Task SaveAsync_ThenInitialize_RoundTripsNormalizedWebSearchSettings()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var service = CreateService(paths);
        await service.InitializeAsync();

        await service.SaveAsync(service.Current with
        {
            WebSearchProvider = " SearXNG ",
            SearchEndpoint = "https://search.example.test/",
        });

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        Assert.Equal("searxng", reloaded.Current.WebSearchProvider);
        Assert.Equal("https://search.example.test", reloaded.Current.SearchEndpoint);
    }

    [Fact]
    public async Task SaveAsync_ThenInitializeFromNewInstance_RoundTripsAllFields()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var defaults = AppSettingsDefaults.Create();
        var service = CreateService(paths);
        await service.InitializeAsync();

        var updated = defaults with
        {
            Providers =
            [
                defaults.Providers[0] with { BaseUrl = "http://127.0.0.1:11434", TimeoutSeconds = 45 },
                defaults.Providers[1] with
                {
                    IsEnabled = true,
                    BaseUrl = "https://api.example.test/v1",
                    ApiKey = "sk-secret",
                    TimeoutSeconds = 60,
                },
            ],
            SelectedProviderId = "openai-compatible",
            SelectedModelId = "gpt-4o-mini",
            SystemPrompt = "Be terse.",
            Temperature = 0.7,
            ContextReferenceBudgetCharacters = 4200,
            WorkspacePath = temp.Path,
            FullAccess = true,
            PlanMode = true,
        };

        await service.SaveAsync(updated);

        Assert.True(File.Exists(paths.SettingsFile));
        var rawJson = await File.ReadAllTextAsync(paths.SettingsFile);
        Assert.Contains("\"kind\": \"Ollama\"", rawJson, StringComparison.Ordinal);

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        Assert.Equal("openai-compatible", reloaded.Current.SelectedProviderId);
        Assert.Equal("gpt-4o-mini", reloaded.Current.SelectedModelId);
        Assert.Equal(0.7, reloaded.Current.Temperature, 3);
        Assert.Equal("Be terse.", reloaded.Current.SystemPrompt);
        Assert.Equal(4200, reloaded.Current.ContextReferenceBudgetCharacters);
        Assert.Equal(temp.Path, reloaded.Current.WorkspacePath);
        Assert.True(reloaded.Current.FullAccess);
        Assert.True(reloaded.Current.PlanMode);
        Assert.Equal("http://127.0.0.1:11434", reloaded.Current.Providers[0].BaseUrl);
        Assert.Equal(45, reloaded.Current.Providers[0].TimeoutSeconds);
        Assert.True(reloaded.Current.Providers[1].IsEnabled);
        Assert.Equal("sk-secret", reloaded.Current.Providers[1].ApiKey);
        Assert.Equal(60, reloaded.Current.Providers[1].TimeoutSeconds);
    }

    [Fact]
    public async Task SaveAsync_ThenInitialize_RoundTripsNormalizedTheme()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var service = CreateService(paths);
        await service.InitializeAsync();
        Assert.Equal("forge", service.Current.Theme);

        await service.SaveAsync(service.Current with { Theme = " Midnight " });

        var rawJson = await File.ReadAllTextAsync(paths.SettingsFile);
        Assert.Contains("\"theme\": \"midnight\"", rawJson, StringComparison.Ordinal);

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        Assert.Equal("midnight", reloaded.Current.Theme);
    }

    [Fact]
    public async Task SaveAsync_ThenInitialize_RoundTripsMonochromeTheme()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var service = CreateService(paths);
        await service.InitializeAsync();

        await service.SaveAsync(service.Current with { Theme = " MONO " });

        var rawJson = await File.ReadAllTextAsync(paths.SettingsFile);
        Assert.Contains("\"theme\": \"mono\"", rawJson, StringComparison.Ordinal);

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        Assert.Equal("mono", reloaded.Current.Theme);
    }

    [Fact]
    public async Task SaveAsync_ThenInitialize_RoundTripsReliabilityAndCloudProviderSettings()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var defaults = AppSettingsDefaults.Create();
        var service = CreateService(paths);
        await service.InitializeAsync();

        var updated = defaults with
        {
            Providers =
            [
                defaults.Providers[0],
                defaults.Providers[1],
                defaults.Providers[2] with
                {
                    IsEnabled = true,
                    ApiKey = "sk-ant-secret",
                    TimeoutSeconds = 90,
                },
                defaults.Providers[3] with
                {
                    IsEnabled = true,
                    ApiKey = "gm-secret",
                    BaseUrl = "https://generativelanguage.googleapis.com/v1beta",
                },
            ],
            SelectedProviderId = "anthropic",
            SelectedModelId = "claude-sonnet-4-5",
            RequestRetries = 4,
            FallbackProviderId = "google-gemini",
            FallbackModelId = "gemini-2.0-flash",
        };

        await service.SaveAsync(updated);

        var rawJson = await File.ReadAllTextAsync(paths.SettingsFile);
        Assert.Contains("\"kind\": \"Anthropic\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"kind\": \"Gemini\"", rawJson, StringComparison.Ordinal);

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        Assert.Equal(4, reloaded.Current.Providers.Count);
        Assert.Equal(4, reloaded.Current.RequestRetries);
        Assert.Equal("google-gemini", reloaded.Current.FallbackProviderId);
        Assert.Equal("gemini-2.0-flash", reloaded.Current.FallbackModelId);
        var anthropic = reloaded.Current.Providers[2];
        Assert.Equal(ProviderKind.Anthropic, anthropic.Kind);
        Assert.True(anthropic.IsEnabled);
        Assert.Equal("sk-ant-secret", anthropic.ApiKey);
        Assert.Equal(90, anthropic.TimeoutSeconds);
        var gemini = reloaded.Current.Providers[3];
        Assert.Equal(ProviderKind.Gemini, gemini.Kind);
        Assert.True(gemini.IsEnabled);
        Assert.Equal("gm-secret", gemini.ApiKey);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta", gemini.BaseUrl);
    }

    [Fact]
    public async Task InitializeAsync_MalformedJson_BacksUpFileRestoresDefaultsAndRepairsFile()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        Directory.CreateDirectory(paths.RootDirectory);
        await File.WriteAllTextAsync(paths.SettingsFile, "{ this is not json");

        var service = CreateService(paths);
        await service.InitializeAsync();

        Assert.NotNull(service.LastLoadWarning);
        Assert.Contains("could not be loaded", service.LastLoadWarning!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("backup", service.LastLoadWarning!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ollama-local", service.Current.SelectedProviderId);

        var backups = Directory.GetFiles(paths.RootDirectory, "settings.json.corrupt-*.bak");
        var backup = Assert.Single(backups);
        Assert.Equal("{ this is not json", await File.ReadAllTextAsync(backup));

        var repaired = await File.ReadAllTextAsync(paths.SettingsFile);
        using var document = JsonDocument.Parse(repaired);
        Assert.True(document.RootElement.TryGetProperty("providers", out _));

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();
        Assert.Null(reloaded.LastLoadWarning);
    }

    [Fact]
    public async Task InitializeAsync_SemanticallyInvalidSettings_BacksUpFileAndRestoresDefaults()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        Directory.CreateDirectory(paths.RootDirectory);
        const string invalidSettings = """
            {
              "providers": [
                {
                  "id": "ollama-local",
                  "displayName": "Broken Ollama",
                  "kind": "Ollama",
                  "baseUrl": "ftp://bad-host",
                  "isEnabled": true,
                  "timeoutSeconds": 30
                }
              ],
              "systemPrompt": "x",
              "temperature": 0.2
            }
            """;
        await File.WriteAllTextAsync(paths.SettingsFile, invalidSettings);

        var service = CreateService(paths);
        await service.InitializeAsync();

        Assert.NotNull(service.LastLoadWarning);
        Assert.Contains("validation failed", service.LastLoadWarning!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Ollama (local)", service.Current.Providers[0].DisplayName);
        Assert.Equal("http://localhost:11434", service.Current.Providers[0].BaseUrl);
        Assert.Single(Directory.GetFiles(paths.RootDirectory, "settings.json.corrupt-*.bak"));
    }

    [Fact]
    public async Task InitializeAsync_UserFileMissingDefaultProvider_DoesNotReAddRemovedProviders()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var defaults = AppSettingsDefaults.Create();
        var partial = defaults with
        {
            Providers = [defaults.Providers[0] with { DisplayName = "Local Ollama" }],
            SystemPrompt = "Custom prompt.",
            Temperature = 0.4,
        };

        var writer = CreateService(paths);
        await writer.SaveAsync(partial);

        var reader = CreateService(paths);
        await reader.InitializeAsync();

        var provider = Assert.Single(reader.Current.Providers);
        Assert.Equal("Local Ollama", provider.DisplayName);
        Assert.Equal("ollama-local", reader.Current.SelectedProviderId);
        Assert.Equal("Custom prompt.", reader.Current.SystemPrompt);
        Assert.Equal(0.4, reader.Current.Temperature, 3);
        Assert.Null(reader.LastLoadWarning);
    }

    [Fact]
    public async Task InitializeAsync_SavedSelectionWasRemoved_FallsBackToRemainingProvider()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var defaults = AppSettingsDefaults.Create();
        var updated = defaults with
        {
            Providers = [defaults.Providers[1], defaults.Providers[2]],
            SelectedProviderId = "openai-compatible",
            SelectedModelId = "gpt-4o",
        };
        var writer = CreateService(paths);
        await writer.SaveAsync(updated);

        // Simulate a settings file whose selected provider no longer exists in the list.
        await File.WriteAllTextAsync(
            paths.SettingsFile,
            (await File.ReadAllTextAsync(paths.SettingsFile))
                .Replace("\"selectedProviderId\": \"openai-compatible\"", "\"selectedProviderId\": \"missing-provider\"", StringComparison.Ordinal));

        var reader = CreateService(paths);
        await reader.InitializeAsync();

        Assert.Equal("openai-compatible", reader.Current.SelectedProviderId);
        Assert.Null(reader.Current.SelectedModelId);
    }

    [Fact]
    public async Task SaveAsync_ThenInitialize_RoundTripsHiddenPresetIds()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var service = CreateService(paths);
        await service.InitializeAsync();

        var updated = AppSettingsDefaults.Create() with
        {
            HiddenPresetIds = [" lmstudio-local ", "strata-local", "LMSTUDIO-LOCAL", ""],
        };
        await service.SaveAsync(updated);

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        Assert.Equal(new[] { "lmstudio-local", "strata-local" }, reloaded.Current.HiddenPresetIds);
    }

    [Fact]
    public async Task SaveAsync_InvalidSettings_ThrowsAndLeavesSavedFileUntouched()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var service = CreateService(paths);
        await service.InitializeAsync();
        await service.SaveAsync(AppSettingsDefaults.Create());
        var before = await File.ReadAllTextAsync(paths.SettingsFile);

        var invalid = AppSettingsDefaults.Create() with { Temperature = 9 };
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync(invalid));

        Assert.Contains("Temperature", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllTextAsync(paths.SettingsFile));
        Assert.Equal(0.2, service.Current.Temperature, 3);
    }

    [Fact]
    public async Task SaveAsync_ThenInitialize_RoundTripsMcpSettingsAndKeepsTokenOutOfSettingsJson()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var service = CreateService(paths);
        await service.InitializeAsync();

        var updated = AppSettingsDefaults.Create() with
        {
            AutoRouteModels = true,
            McpEnabled = true,
            McpServerUrl = "https://mcp.example.test/mcp",
            McpAccessToken = "mcp-secret-token",
        };

        await service.SaveAsync(updated);

        var rawJson = await File.ReadAllTextAsync(paths.SettingsFile);
        Assert.DoesNotContain("mcp-secret-token", rawJson, StringComparison.Ordinal);
        Assert.True(File.Exists(paths.ApiKeysFile));

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        Assert.True(reloaded.Current.AutoRouteModels);
        Assert.True(reloaded.Current.McpEnabled);
        Assert.Equal("https://mcp.example.test/mcp", reloaded.Current.McpServerUrl);
        Assert.Equal("mcp-secret-token", reloaded.Current.McpAccessToken);
    }

    [Fact]
    public async Task SaveAsync_ThenInitialize_RoundTripsPermissionAndTrustSettings()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var trusted = Path.Combine(temp.Path, "trusted-workspace") + Path.DirectorySeparatorChar;
        var service = CreateService(paths);
        await service.InitializeAsync();

        var updated = AppSettingsDefaults.Create() with
        {
            ToolPermissionRules =
            [
                new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "edit_file", PathPattern = "src/**" },
                new ToolPermissionRule { Action = ToolPermissionAction.Ask, Tool = "run_command" },
            ],
            AllowedCommands = [" dotnet build* ", "git status", "DOTNET BUILD*"],
            DeniedCommands = ["rm *", " rm * "],
            ProtectedPaths = [".git/**", " secrets/** "],
            TrustedWorkspacePaths = [trusted],
        };

        await service.SaveAsync(updated);

        var rawJson = await File.ReadAllTextAsync(paths.SettingsFile);
        Assert.Contains("toolPermissionRules", rawJson, StringComparison.Ordinal);
        Assert.Contains("trustedWorkspacePaths", rawJson, StringComparison.Ordinal);

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        Assert.Equal(2, reloaded.Current.ToolPermissionRules.Count);
        Assert.Equal(ToolPermissionAction.Deny, reloaded.Current.ToolPermissionRules[0].Action);
        Assert.Equal("edit_file", reloaded.Current.ToolPermissionRules[0].Tool);
        Assert.Equal("src/**", reloaded.Current.ToolPermissionRules[0].PathPattern);
        Assert.Null(reloaded.Current.ToolPermissionRules[1].PathPattern);
        Assert.Equal(["dotnet build*", "git status"], reloaded.Current.AllowedCommands);
        Assert.Equal(["rm *"], reloaded.Current.DeniedCommands);
        Assert.Equal([".git/**", "secrets/**"], reloaded.Current.ProtectedPaths);
        Assert.Equal([Path.TrimEndingDirectorySeparator(trusted)], reloaded.Current.TrustedWorkspacePaths);
    }

    [Fact]
    public async Task SaveAsync_ExplicitEmptyProtectedPaths_IsPreserved()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var service = CreateService(paths);
        await service.InitializeAsync();

        await service.SaveAsync(AppSettingsDefaults.Create() with { ProtectedPaths = [] });

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        Assert.Empty(reloaded.Current.ProtectedPaths);
    }

    [Fact]
    public async Task InitializeAsync_LegacySettingsWithoutPermissionFields_UseDefaultProtectedPaths()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        Directory.CreateDirectory(paths.RootDirectory);
        const string legacyJson = """
            {
              "providers": [
                {
                  "id": "ollama-local",
                  "displayName": "Ollama (local)",
                  "kind": "Ollama",
                  "baseUrl": "http://127.0.0.1:11434",
                  "isEnabled": true,
                  "timeoutSeconds": 45
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(paths.SettingsFile, legacyJson);

        var service = CreateService(paths);
        await service.InitializeAsync();

        Assert.Null(service.LastLoadWarning);
        Assert.Equal([".git/**", ".mosmos/**"], service.Current.ProtectedPaths);
        Assert.Empty(service.Current.ToolPermissionRules);
        Assert.Empty(service.Current.AllowedCommands);
        Assert.Empty(service.Current.DeniedCommands);
        Assert.Empty(service.Current.TrustedWorkspacePaths);
    }

    [Fact]
    public async Task Constructor_WithoutConfiguredDefaults_FallsBackToBuiltInDefaults()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var service = new JsonSettingsService(
            paths,
            Options.Create(new MOSMOSOptions { Settings = null }),
            NullLogger<JsonSettingsService>.Instance);

        await service.InitializeAsync();

        Assert.Equal(4, service.Current.Providers.Count);
        Assert.Equal("ollama-local", service.Current.Providers[0].Id);
    }

    [Fact]
    public async Task SaveAsync_ThenInitialize_RoundTripsNormalizedProviderLocalControls()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);
        var defaults = AppSettingsDefaults.Create();
        var service = CreateService(paths);
        await service.InitializeAsync();

        await service.SaveAsync(defaults with
        {
            Providers =
            [
                defaults.Providers[0] with
                {
                    ContextWindowTokens = 16384,
                    MaxOutputTokens = 2048,
                    ReasoningEffort = " HIGH ",
                    KeepAlive = " 30m ",
                },
            ],
        });

        var reloaded = CreateService(paths);
        await reloaded.InitializeAsync();

        Assert.Null(reloaded.LastLoadWarning);
        var provider = reloaded.Current.Providers[0];
        Assert.Equal(16384, provider.ContextWindowTokens);
        Assert.Equal(2048, provider.MaxOutputTokens);
        Assert.Equal("high", provider.ReasoningEffort);
        Assert.Equal("30m", provider.KeepAlive);
    }

    private static JsonSettingsService CreateService(MOSMOSPaths paths, AppSettings? defaults = null) =>
        new(
            paths,
            Options.Create(new MOSMOSOptions { Settings = defaults ?? AppSettingsDefaults.Create() }),
            NullLogger<JsonSettingsService>.Instance);
}

public sealed class FileLoggerProviderTests
{
    [Fact]
    public void Logger_WritesFormattedMessagesAndExceptionsToDailyLogFile()
    {
        using var temp = new TempDirectory();
        var paths = new MOSMOSPaths(temp.Path);

        using (var provider = new FileLoggerProvider(paths, LogLevel.Information))
        {
            var logger = provider.CreateLogger("MOSMOS.Tests");
            logger.LogInformation("Hello {Name} number {Number}", "MOSMOS", 42);
            logger.LogDebug("this debug line must be filtered");
            logger.LogError(new InvalidOperationException("boom"), "Failure occurred");
        }

        var logFile = Assert.Single(Directory.GetFiles(paths.LogsDirectory, "mosmos-*.log"));
        var text = File.ReadAllText(logFile);

        Assert.Contains("[INFO] MOSMOS.Tests: Hello MOSMOS number 42", text, StringComparison.Ordinal);
        Assert.Contains("[ERROR] MOSMOS.Tests: Failure occurred", text, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException: boom", text, StringComparison.Ordinal);
        Assert.DoesNotContain("this debug line must be filtered", text, StringComparison.Ordinal);
    }
}

public sealed class ConfigurationBindingTests
{
    [Fact]
    public void MOSMOSOptions_BindsNestedSettingsAndEnumValuesFromJson()
    {
        const string json = """
            {
              "MOSMOS": {
                "Settings": {
                  "providers": [
                    {
                      "id": "ollama-local",
                      "displayName": "Ollama (local)",
                      "kind": "Ollama",
                      "baseUrl": "http://localhost:11434",
                      "apiKey": "",
                      "isEnabled": true,
                      "timeoutSeconds": 90
                    },
                    {
                      "id": "compatible",
                      "displayName": "Compatible",
                      "kind": "OpenAiCompatible",
                      "baseUrl": "https://api.example.test/v1",
                      "apiKey": "sk-test",
                      "isEnabled": true,
                      "timeoutSeconds": 60
                    }
                  ],
                  "selectedProviderId": "compatible",
                  "selectedModelId": "model-1",
                  "systemPrompt": "Test prompt",
                  "temperature": 0.5
                }
              }
            }
            """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();

        var options = configuration.GetSection(MOSMOSOptions.SectionName).Get<MOSMOSOptions>();

        Assert.NotNull(options);
        Assert.NotNull(options!.Settings);
        var settings = options.Settings!;
        Assert.Equal(2, settings.Providers.Count);
        Assert.Equal(ProviderKind.Ollama, settings.Providers[0].Kind);
        Assert.Equal(90, settings.Providers[0].TimeoutSeconds);
        Assert.Equal(ProviderKind.OpenAiCompatible, settings.Providers[1].Kind);
        Assert.Equal("sk-test", settings.Providers[1].ApiKey);
        Assert.Equal("compatible", settings.SelectedProviderId);
        Assert.Equal("model-1", settings.SelectedModelId);
        Assert.Equal("Test prompt", settings.SystemPrompt);
        Assert.Equal(0.5, settings.Temperature, 3);
    }
}

public sealed class DependencyInjectionTests
{
    [Fact]
    public void AddMOSMOSServices_ResolvesCoreServicesAndAllProviderAdapters()
    {
        using var temp = new TempDirectory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.AddMOSMOSServices(new MOSMOSPaths(temp.Path));

        using var provider = services.BuildServiceProvider();

        Assert.IsType<JsonSettingsService>(provider.GetRequiredService<ISettingsService>());
        Assert.IsType<ChatService>(provider.GetRequiredService<IChatService>());
        Assert.IsType<ModelCatalogService>(provider.GetRequiredService<IModelCatalogService>());
        Assert.IsType<ChatProviderRegistry>(provider.GetRequiredService<IChatProviderRegistry>());

        var adapters = provider.GetServices<IChatProvider>().ToList();
        Assert.Equal(4, adapters.Count);
        Assert.Contains(adapters, adapter => adapter is OllamaChatProvider);
        Assert.Contains(adapters, adapter => adapter is OpenAiCompatibleChatProvider);
        Assert.Contains(adapters, adapter => adapter is AnthropicChatProvider);
        Assert.Contains(adapters, adapter => adapter is GeminiChatProvider);
        var registry = provider.GetRequiredService<IChatProviderRegistry>();
        Assert.Equal(ProviderKind.Ollama, registry.Resolve(ProviderKind.Ollama).Kind);
        Assert.Equal(ProviderKind.OpenAiCompatible, registry.Resolve(ProviderKind.OpenAiCompatible).Kind);
        Assert.Equal(ProviderKind.Anthropic, registry.Resolve(ProviderKind.Anthropic).Kind);
        Assert.Equal(ProviderKind.Gemini, registry.Resolve(ProviderKind.Gemini).Kind);
    }
}
