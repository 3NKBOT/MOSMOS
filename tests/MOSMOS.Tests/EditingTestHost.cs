using System.Text.Json;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Abstractions;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Changes;
using MOSMOS.Tools.Checkpoints;
using MOSMOS.Tools.DependencyInjection;
using MOSMOS.Tools.Editing;
using Microsoft.Extensions.DependencyInjection;

namespace MOSMOS.Tests;

/// <summary>
/// Isolated editing-engine test host: workspace and application data live under one temp directory so tests never
/// touch the real %LOCALAPPDATA%\MOSMOS store or the repository.
/// </summary>
internal sealed class EditingTestHost : IDisposable
{
    private readonly TempDirectory _temp;
    private readonly ServiceProvider _provider;

    public EditingTestHost(Action<IServiceCollection>? configure = null, IGitCommandRunner? gitCommandRunner = null)
    {
        _temp = new TempDirectory();
        WorkspaceRoot = Path.Combine(_temp.Path, "workspace");
        AppDataRoot = Path.Combine(_temp.Path, "appdata");
        Directory.CreateDirectory(WorkspaceRoot);
        Directory.CreateDirectory(AppDataRoot);

        var services = new ServiceCollection();
        services.AddLogging();
        var paths = new MOSMOSPaths(AppDataRoot);
        services.AddSingleton(paths);
        services.AddSingleton<IApplicationDataPaths>(paths);
        configure?.Invoke(services);
        services.AddMOSMOSTools();
        services.AddMOSMOSEditing();
        if (gitCommandRunner is not null)
        {
            // Registered last so the single IGitCommandRunner resolution inside GitWorkspaceService uses it.
            services.AddSingleton(gitCommandRunner);
        }

        _provider = services.BuildServiceProvider();

        Dispatcher = _provider.GetRequiredService<IToolDispatcher>();
        Editing = _provider.GetRequiredService<WorkspaceEditingService>();
        Changes = _provider.GetRequiredService<IWorkspaceChangeManager>();
        Checkpoints = _provider.GetRequiredService<IWorkspaceCheckpointService>();
        ReadTracker = _provider.GetRequiredService<WorkspaceReadTracker>();
        UnsavedBuffers = _provider.GetRequiredService<UnsavedBufferRegistry>();
        Services = _provider;
        Paths = paths;
    }

    public string WorkspaceRoot { get; }

    public string AppDataRoot { get; }

    public MOSMOSPaths Paths { get; }

    public IServiceProvider Services { get; }

    public IToolDispatcher Dispatcher { get; }

    public WorkspaceEditingService Editing { get; }

    public IWorkspaceChangeManager Changes { get; }

    public IWorkspaceCheckpointService Checkpoints { get; }

    public WorkspaceReadTracker ReadTracker { get; }

    public UnsavedBufferRegistry UnsavedBuffers { get; }

    public string WorkspacePath(string relative) => Path.Combine(WorkspaceRoot, relative.Replace('/', Path.DirectorySeparatorChar));

    public Task<ToolResult> CallAsync(
        string toolName,
        object arguments,
        string? taskId = "task-1",
        Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>>? approval = null,
        CancellationToken cancellationToken = default,
        ToolPermissionPolicy? policy = null,
        bool allowOutsideWorkspace = false)
    {
        var context = new ToolExecutionContext
        {
            WorkspaceRoot = WorkspaceRoot,
            TaskId = taskId,
            ApprovalHandler = approval,
            PermissionPolicy = policy,
            AllowOutsideWorkspace = allowOutsideWorkspace,
        };
        var call = new ToolCall("call-" + Guid.NewGuid().ToString("N")[..8], toolName, JsonSerializer.Serialize(arguments));
        return Dispatcher.DispatchAsync(call, context, cancellationToken);
    }

    public Task<ToolResult> ReadAsync(string path, string? taskId = "task-1") =>
        CallAsync("read_file", new { path }, taskId);

    public void Dispose()
    {
        _provider.Dispose();
        _temp.Dispose();
    }
}

/// <summary>Scriptable Git command runner used to verify Git checkpoint behaviour without a Git installation.</summary>
internal sealed class FakeGitCommandRunner : IGitCommandRunner
{
    private readonly Func<IReadOnlyList<string>, GitCommandResult> _handler;

    public FakeGitCommandRunner(bool isAvailable, Func<IReadOnlyList<string>, GitCommandResult> handler)
    {
        IsAvailable = isAvailable;
        _handler = handler;
    }

    public bool IsAvailable { get; }

    public List<IReadOnlyList<string>> Calls { get; } = [];

    public Task<GitCommandResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        Calls.Add(arguments.ToArray());
        return Task.FromResult(_handler(arguments));
    }

    public static FakeGitCommandRunner GitRepository(string? stashObject = "0123456789abcdef0123456789abcdef01234567") =>
        new(true, arguments =>
        {
            var joined = string.Join(' ', arguments);
            return joined switch
            {
                "rev-parse --is-inside-work-tree" => new GitCommandResult(0, "true\n", string.Empty),
                "symbolic-ref --short -q HEAD" => new GitCommandResult(0, "main\n", string.Empty),
                "rev-parse HEAD" => new GitCommandResult(0, "1111111111111111111111111111111111111111\n", string.Empty),
                "status --porcelain" => new GitCommandResult(0, " M README.md\n?? new-file.txt\n", string.Empty),
                _ when joined.StartsWith("stash create", StringComparison.Ordinal) =>
                    stashObject is null
                        ? new GitCommandResult(1, string.Empty, "no changes")
                        : new GitCommandResult(0, stashObject + "\n", string.Empty),
                _ => new GitCommandResult(1, string.Empty, "unexpected git command: " + joined),
            };
        });
}
