using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Services;
using MOSMOS.Tools.Changes;
using MOSMOS.Tools.Checkpoints;
using MOSMOS.Tools.Computer;
using MOSMOS.Tools.Editing;
using MOSMOS.Tools.Execution;
using MOSMOS.Tools.Web;
using MOSMOS.Tools.Subagents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MOSMOS.Tools.DependencyInjection;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the read-only workspace tools, the ask_user question tool, the tool registry/dispatcher, the per-task
    /// read baseline tracker and the shared unsaved-editor-buffer registry. Call
    /// <see cref="AddMOSMOSEditing"/> to add the file modification tools.
    /// </summary>
    public static IServiceCollection AddMOSMOSTools(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<WorkspaceReadTracker>();
        services.AddSingleton<UnsavedBufferRegistry>();
        services.AddSingleton<IUnsavedBufferProvider>(provider => provider.GetRequiredService<UnsavedBufferRegistry>());

        services.AddSingleton<ITool, ListFilesTool>();
        services.AddSingleton<ITool, ReadFileTool>();
        services.AddSingleton<ITool, SearchFilesTool>();
        services.AddSingleton<ITool, GetFileInfoTool>();
        services.AddSingleton<ITool, GetProjectStructureTool>();
        services.AddSingleton<ITool, AskUserTool>();
        services.AddSingleton<IToolDispatcher, ToolRegistry>();

        return services;
    }

    public static IServiceCollection AddMOSMOSInternet(this IServiceCollection services)
    {
        services.AddSingleton<WebResearchClient>();
        services.AddSingleton<ITool, SearchWebTool>();
        services.AddSingleton<ITool, ReadWebpageTool>();
        return services;
    }

    public static IServiceCollection AddMOSMOSSubagents(this IServiceCollection services)
    {
        services.AddSingleton<ITool, DelegateSubagentsTool>();
        return services;
    }

    /// <summary>
    /// Registers the Milestone 3 project editing engine: change journal, checkpoints (Git-aware with local backup
    /// fallback), the safe editing service, and the five file modification tools (create_file, write_file, edit_file,
    /// replace_text, delete_file). Re-registers <see cref="IToolDispatcher"/> so the agent sees every registered tool
    /// and the change verifier used by the agent loop.
    /// </summary>
    public static IServiceCollection AddMOSMOSEditing(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<WorkspaceReadTracker>();
        services.TryAddSingleton<UnsavedBufferRegistry>();
        services.TryAddSingleton<IUnsavedBufferProvider>(provider => provider.GetRequiredService<UnsavedBufferRegistry>());

        services.AddSingleton<IGitCommandRunner, GitProcessRunner>();
        services.AddSingleton<IGitWorkspaceService, GitWorkspaceService>();
        services.AddSingleton<WorkspaceChangeManager>();
        services.AddSingleton<IWorkspaceChangeManager>(provider => provider.GetRequiredService<WorkspaceChangeManager>());
        services.AddSingleton<IChangeVerifier>(provider => provider.GetRequiredService<WorkspaceChangeManager>());
        services.AddSingleton<IWorkspaceCheckpointService, WorkspaceCheckpointService>();
        services.AddSingleton<WorkspaceEditingService>();

        services.AddSingleton<ITool, CreateFileTool>();
        services.AddSingleton<ITool, WriteFileTool>();
        services.AddSingleton<ITool, EditFileTool>();
        services.AddSingleton<ITool, ReplaceTextTool>();
        services.AddSingleton<ITool, DeleteFileTool>();
        services.AddSingleton<ITool, ApplyPatchTool>();

        // Last registration wins for the single IToolDispatcher: the registry now contains read-only + editing tools.
        services.AddSingleton<IToolDispatcher, ToolRegistry>();

        return services;
    }

    /// <summary>
    /// Registers Milestone 4 autonomous execution tools (build_project, run_tests, run_command) and the managed
    /// background job tools (job_start, job_output, job_stop).
    /// </summary>
    public static IServiceCollection AddMOSMOSExecution(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<BackgroundJobManager>();
        services.AddSingleton<ITool, BuildProjectTool>();
        services.AddSingleton<ITool, RunTestsTool>();
        services.AddSingleton<ITool, RunCommandTool>();
        services.AddSingleton<ITool, JobStartTool>();
        services.AddSingleton<ITool, JobOutputTool>();
        services.AddSingleton<ITool, JobStopTool>();
        services.AddSingleton<IToolDispatcher, ToolRegistry>();

        return services;
    }

    /// <summary>
    /// Registers Gap 9 desktop computer-use tools: read-only screen/window/UIA observation (capture_screen,
    /// list_windows, get_ui_tree) and approval-gated input synthesis (activate_window, mouse_click, type_text,
    /// key_press).
    /// </summary>
    public static IServiceCollection AddMOSMOSComputer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IComputerAutomation, WindowsComputerAutomation>();
        services.AddSingleton<ITool, CaptureScreenTool>();
        services.AddSingleton<ITool, ListWindowsTool>();
        services.AddSingleton<ITool, GetUiTreeTool>();
        services.AddSingleton<ITool, ActivateWindowTool>();
        services.AddSingleton<ITool, MouseClickTool>();
        services.AddSingleton<ITool, TypeTextTool>();
        services.AddSingleton<ITool, KeyPressTool>();
        services.AddSingleton<IToolDispatcher, ToolRegistry>();

        return services;
    }
}
