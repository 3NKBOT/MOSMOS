using System.Windows;
using MOSMOS.Core.Abstractions;
using MOSMOS.Context;
using MOSMOS.Core.DependencyInjection;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Mcp;
using MOSMOS.Core.Services;
using MOSMOS.Desktop.Services;
using MOSMOS.Tools;
using MOSMOS.Memory;
using MOSMOS.Desktop.ViewModels;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Infrastructure.DependencyInjection;
using MOSMOS.Infrastructure.Logging;
using MOSMOS.Tools.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Desktop;

public partial class App : Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        IHost? host = null;
        try
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                Args = e.Args,
                ContentRootPath = AppContext.BaseDirectory,
            });

            var paths = MOSMOSPaths.CreateDefault();

            // Use only the debugger sink and the daily file sink. Clearing console providers prevents a console
            // window from appearing behind the WPF shell.
            builder.Logging.ClearProviders();
            builder.Logging.AddDebug();
            builder.Logging.AddProvider(new FileLoggerProvider(paths, LogLevel.Trace));

            builder.Services.Configure<MOSMOSOptions>(
                builder.Configuration.GetSection(MOSMOSOptions.SectionName));

            builder.Services.AddMOSMOSServices(paths);
            builder.Services.AddMOSMOSAgent();
            builder.Services.AddMOSMOSTools();
            builder.Services.AddMOSMOSInternet();
            builder.Services.AddMOSMOSSubagents();
            builder.Services.AddMOSMOSEditing();
            builder.Services.AddMOSMOSExecution();
            builder.Services.AddMOSMOSComputer();
            builder.Services.AddMOSMOSContext();
            builder.Services.AddMOSMOSMemory();
            builder.Services.AddSingleton<IModelRouter, RuleBasedModelRouter>();
            builder.Services.AddSingleton<ToolRegistry>();
            builder.Services.AddSingleton<WorkspaceExplorerService>();
            builder.Services.AddSingleton<WorkspacePanelViewModel>();
            builder.Services.AddSingleton<McpToolDispatcher>(provider => new McpToolDispatcher(
                provider.GetRequiredService<ToolRegistry>(),
                provider.GetRequiredService<IMcpClient>(),
                () => provider.GetRequiredService<ISettingsService>().Current.McpEnabled,
                provider.GetRequiredService<ILogger<McpToolDispatcher>>()));
            builder.Services.AddSingleton<IToolDispatcher>(provider => provider.GetRequiredService<McpToolDispatcher>());
            builder.Services.AddSingleton<ProjectContextService>();
            builder.Services.AddSingleton<AgentOrchestrator>();
            builder.Services.AddSingleton<IAgent, ProjectAwareAgent>();
            builder.Services.AddSingleton<ITool, UpdateTaskPlanTool>();
            builder.Services.AddSingleton<ITool, RememberProjectFactTool>();
            builder.Services.AddSingleton<ITool, FindDefinitionTool>();
            builder.Services.AddSingleton<ITool, FindReferencesTool>();
            builder.Services.AddSingleton<ITool, ReadSymbolTool>();
            builder.Services.AddSingleton<ITool, CodeDiagnosticsTool>();
            builder.Services.AddSingleton<ITool, GetRepoMapTool>();
            builder.Services.AddSingleton(_ => new ChatHistoryStore(paths.RootDirectory));
            builder.Services.AddSingleton<ThemeService>();
            builder.Services.AddSingleton<LocalizationService>();
            builder.Services.AddSingleton<SettingsViewModel>();
            builder.Services.AddSingleton<MainViewModel>();
            builder.Services.AddSingleton<MainWindow>();

            host = builder.Build();
            _host = host;
            RegisterGlobalExceptionHandlers(host.Services.GetRequiredService<ILoggerFactory>());

            await host.StartAsync();

            var settingsService = host.Services.GetRequiredService<ISettingsService>();
            await settingsService.InitializeAsync();

            if (HeadlessCliOptions.TryParse(e.Args, out var cliOptions) && cliOptions is not null)
            {
                var exitCode = await RunHeadlessAsync(host.Services, settingsService, cliOptions);
                Shutdown(exitCode);
                return;
            }

            host.Services.GetRequiredService<ThemeService>().Apply(settingsService.Current);
            host.Services.GetRequiredService<LocalizationService>().Apply(settingsService.Current.Language);

            var window = host.Services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            var logger = host?.Services.GetService<ILoggerFactory>()?.CreateLogger("MOSMOS.Startup");
            logger?.LogCritical(ex, "MOSMOS failed to start.");
            MessageBox.Show(
                $"MOSMOS could not start.\n\n{ex.Message}",
                "MOSMOS",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static async Task<int> RunHeadlessAsync(
        IServiceProvider services,
        ISettingsService settingsService,
        HeadlessCliOptions options)
    {
        var settings = settingsService.Current;
        var providerId = settings.SelectedProviderId ?? "ollama-local";
        var modelId = settings.SelectedModelId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            Console.Error.WriteLine("No model selected in settings.");
            return 1;
        }

        var agent = services.GetRequiredService<IAgent>();
        var workspace = options.WorkspacePath ?? settings.WorkspacePath;
        var task = new MOSMOS.Core.Agents.AgentTask
        {
            UserRequest = options.Prompt,
            ProviderId = providerId,
            ModelId = modelId,
            Temperature = settings.Temperature,
        };
        var context = new MOSMOS.Core.Agents.AgentExecutionContext
        {
            TaskId = task.TaskId,
            WorkspaceRoot = workspace ?? string.Empty,
            GeneralChat = string.IsNullOrWhiteSpace(workspace),
            MaxIterations = settings.AgentMaxIterations,
        };

        var result = await agent.RunAsync(task, context);
        if (result.Succeeded)
        {
            Console.Out.WriteLine(result.FinalResponse);
            return 0;
        }

        Console.Error.WriteLine(result.Error ?? "Agent execution failed.");
        return 1;
    }

    private void RegisterGlobalExceptionHandlers(ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("MOSMOS.Unhandled");

        DispatcherUnhandledException += (_, args) =>
        {
            logger.LogCritical(args.Exception, "Unhandled exception on the WPF dispatcher.");
            args.Handled = true;
            TryShowUnhandledError(args.Exception);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            logger.LogError(args.Exception, "Unobserved task exception.");
            args.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            logger.LogCritical(
                args.ExceptionObject as Exception,
                "Unhandled application-domain exception. IsTerminating={IsTerminating}.",
                args.IsTerminating);
        };
    }

    private static void TryShowUnhandledError(Exception exception)
    {
        try
        {
            MessageBox.Show(
                $"MOSMOS encountered an unexpected error and will keep running.\n\n{exception.Message}",
                "MOSMOS",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // Reporting is best-effort; never let it mask the original failure.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        var host = _host;
        _host = null;

        if (host is not null)
        {
            var logger = host.Services.GetService<ILoggerFactory>()?.CreateLogger("MOSMOS.Shutdown");
            try
            {
                host.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "The MOSMOS host did not stop cleanly.");
            }
            finally
            {
                host.Dispose();
            }
        }

        base.OnExit(e);
    }
}
