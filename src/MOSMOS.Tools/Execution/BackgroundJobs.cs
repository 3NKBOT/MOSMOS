using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MOSMOS.Models;

namespace MOSMOS.Tools.Execution;

public sealed record BackgroundJobStartResult(bool Success, string? JobId, int ProcessId, string? Error)
{
    public static BackgroundJobStartResult Ok(string jobId, int processId) => new(true, jobId, processId, null);

    public static BackgroundJobStartResult Fail(string error) => new(false, null, 0, error);
}

public sealed record BackgroundJobSnapshot(
    bool Running,
    bool Stopped,
    bool OutputDrained,
    int? ExitCode,
    int ProcessId,
    string? Label,
    TimeSpan Elapsed,
    string Output,
    bool HasMoreOutput,
    bool EarlierOutputDropped);

public sealed record BackgroundJobReadResult(
    bool Found,
    string JobId,
    BackgroundJobSnapshot? Snapshot,
    IReadOnlyList<string> ActiveJobIds);

/// <summary>
/// Owns long-running child processes started by the agent. Each job keeps a bounded ring buffer of its combined
/// stdout/stderr so output can be polled incrementally without blocking a model request. All jobs are killed when
/// the manager is disposed (application shutdown).
/// </summary>
public sealed class BackgroundJobManager : IDisposable
{
    private const int DefaultBufferCapacityCharacters = 64 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, BackgroundJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _bufferCapacity;
    private int _nextId;
    private bool _disposed;

    public BackgroundJobManager()
        : this(DefaultBufferCapacityCharacters)
    {
    }

    public BackgroundJobManager(int bufferCapacityCharacters)
    {
        _bufferCapacity = Math.Max(2048, bufferCapacityCharacters);
    }

    public IReadOnlyList<string> ActiveJobIds
    {
        get
        {
            lock (_gate)
            {
                return _jobs.Keys.ToArray();
            }
        }
    }

    public BackgroundJobStartResult Start(
        string? workspaceRoot,
        string executable,
        string arguments,
        string workingDirectory,
        string? label)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return BackgroundJobStartResult.Fail("The background job manager is shutting down.");
            }

            var id = $"job-{++_nextId}";
            var job = new BackgroundJob(id, _bufferCapacity, label);
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = arguments,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                startInfo.Environment["MOSMOS_JOB_ID"] = id;

                var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data is null)
                    {
                        job.MarkStreamDone();
                    }
                    else
                    {
                        job.Append(e.Data + Environment.NewLine);
                    }
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is null)
                    {
                        job.MarkStreamDone();
                    }
                    else
                    {
                        job.Append("[stderr] " + e.Data + Environment.NewLine);
                    }
                };
                process.Exited += (_, _) => job.MarkExited(ReadExitCode(process));

                try
                {
                    if (!process.Start())
                    {
                        process.Dispose();
                        return BackgroundJobStartResult.Fail($"The process '{executable}' could not be started.");
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
                {
                    process.Dispose();
                    return BackgroundJobStartResult.Fail($"Could not start '{executable}': {ex.Message}");
                }

                job.Attach(process);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                try
                {
                    if (process.HasExited)
                    {
                        job.MarkExited(process.ExitCode);
                    }
                }
                catch (InvalidOperationException)
                {
                    // The process already exited and was cleaned up; its exit handler keeps the recorded state.
                }

                _jobs[id] = job;
                return BackgroundJobStartResult.Ok(id, process.Id);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                job.Dispose();
                return BackgroundJobStartResult.Fail($"Could not start '{executable}': {ex.Message}");
            }
        }
    }

    public async Task<BackgroundJobReadResult> ReadOutputAsync(
        string jobId,
        int waitSeconds,
        int maxChars,
        CancellationToken cancellationToken)
    {
        BackgroundJob? job;
        lock (_gate)
        {
            _jobs.TryGetValue(jobId, out job);
        }

        if (job is null)
        {
            return new BackgroundJobReadResult(false, jobId, null, ActiveJobIds);
        }

        var wait = Math.Clamp(waitSeconds, 0, 30);
        var deadline = DateTime.UtcNow.AddSeconds(wait);
        var drainDeadline = DateTime.UtcNow.AddSeconds(1);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = job.ReadSnapshot(Math.Clamp(maxChars, 1, 16_000));
            if (snapshot.Output.Length > 0)
            {
                return new BackgroundJobReadResult(true, jobId, snapshot, []);
            }

            var now = DateTime.UtcNow;
            if (snapshot.Running)
            {
                if (wait <= 0 || now >= deadline)
                {
                    return new BackgroundJobReadResult(true, jobId, snapshot, []);
                }
            }
            else if (snapshot.OutputDrained || now >= drainDeadline)
            {
                return new BackgroundJobReadResult(true, jobId, snapshot, []);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(80), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<(bool Found, bool Stopped, int? ExitCode)> StopAsync(string jobId, CancellationToken cancellationToken)
    {
        BackgroundJob? job;
        lock (_gate)
        {
            _jobs.TryGetValue(jobId, out job);
        }

        if (job is null)
        {
            return (false, false, null);
        }

        await job.StopAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        var snapshot = job.ReadSnapshot(1);
        return (true, snapshot.Stopped || !snapshot.Running, snapshot.ExitCode);
    }

    public void Dispose()
    {
        List<BackgroundJob> jobs;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            jobs = _jobs.Values.ToList();
            _jobs.Clear();
        }

        foreach (var job in jobs)
        {
            try
            {
                job.Dispose();
            }
            catch
            {
                // Best-effort shutdown cleanup.
            }
        }
    }

    private static int? ReadExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private sealed class BackgroundJob : IDisposable
    {
        private readonly object _gate = new();
        private readonly StringBuilder _buffer = new();
        private readonly int _capacity;
        private readonly string? _label;
        private readonly DateTime _startedAt = DateTime.UtcNow;
        private Process? _process;
        private int _processId;
        private bool _processDisposalScheduled;
        private DateTime? _endedAt;
        private long _totalProduced;
        private long _consumed;
        private int _streamsDone;
        private bool _running;
        private bool _stopped;
        private bool _disposed;
        private int? _exitCode;

        public BackgroundJob(string id, int capacity, string? label)
        {
            Id = id;
            _capacity = capacity;
            _label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        }

        public string Id { get; }

        public void Attach(Process process)
        {
            lock (_gate)
            {
                _process = process;
                try
                {
                    _processId = process.Id;
                }
                catch (InvalidOperationException)
                {
                    _processId = 0;
                }

                _running = true;
            }
        }

        public void Append(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _buffer.Append(text);
                _totalProduced += text.Length;
                if (_buffer.Length > _capacity)
                {
                    _buffer.Remove(0, _buffer.Length - _capacity);
                }
            }
        }

        public void MarkStreamDone()
        {
            Process? toDispose;
            lock (_gate)
            {
                _streamsDone++;
                toDispose = TakeFinishedProcessLocked();
            }

            DisposeProcess(toDispose);
        }

        public void MarkExited(int? exitCode)
        {
            Process? toDispose;
            var scheduleDisposal = false;
            lock (_gate)
            {
                if (!_running && _endedAt is not null)
                {
                    return;
                }

                _running = false;
                _endedAt ??= DateTime.UtcNow;
                if (exitCode is not null)
                {
                    _exitCode ??= exitCode;
                }

                toDispose = TakeFinishedProcessLocked();
                // A grandchild may keep the pipes open indefinitely; do not retain the Process
                // handle for the app's lifetime waiting for EOF that may never come.
                scheduleDisposal = toDispose is null && _process is not null && !_processDisposalScheduled && !_disposed;
                _processDisposalScheduled = _processDisposalScheduled || scheduleDisposal;
            }

            DisposeProcess(toDispose);
            if (scheduleDisposal)
            {
                _ = DisposeProcessAfterGraceAsync();
            }
        }

        // The job record (buffer, exit code) stays addressable via job_output/job_stop after exit,
        // but the Process object itself is released as soon as the job has exited and its output
        // streams have drained, so finished jobs do not leak handles/async readers for app lifetime.
        private Process? TakeFinishedProcessLocked()
        {
            if (_disposed || _running || _endedAt is null || _streamsDone < 2 || _process is null)
            {
                return null;
            }

            var process = _process;
            _process = null;
            return process;
        }

        private async Task DisposeProcessAfterGraceAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            Process? toDispose;
            lock (_gate)
            {
                if (_disposed || _running || _endedAt is null)
                {
                    return;
                }

                toDispose = _process;
                _process = null;
            }

            DisposeProcess(toDispose);
        }

        private static void DisposeProcess(Process? process)
        {
            if (process is null)
            {
                return;
            }

            try
            {
                process.Dispose();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The process handle may already be disposed or exited; there is nothing left to release.
            }
        }

        public BackgroundJobSnapshot ReadSnapshot(int maxChars)
        {
            lock (_gate)
            {
                var dropped = _totalProduced - _buffer.Length;
                var start = Math.Max(_consumed, dropped);
                var earlierDropped = _consumed < dropped && _totalProduced > 0;
                var available = (int)Math.Min(maxChars, Math.Max(0, _totalProduced - start));
                var offsetInBuffer = (int)Math.Max(0, start - dropped);
                if (offsetInBuffer > _buffer.Length)
                {
                    offsetInBuffer = _buffer.Length;
                }

                available = Math.Min(available, _buffer.Length - offsetInBuffer);
                var text = available > 0 ? _buffer.ToString(offsetInBuffer, available) : string.Empty;
                _consumed = start + text.Length;
                var hasMore = _consumed < _totalProduced;
                var elapsed = (_endedAt ?? DateTime.UtcNow) - _startedAt;
                var exitCode = _running ? null : _exitCode;
                var processId = _processId;

                return new BackgroundJobSnapshot(
                    _running,
                    _stopped,
                    _streamsDone >= 2,
                    exitCode,
                    processId,
                    _label,
                    elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed,
                    text,
                    hasMore,
                    earlierDropped);
            }
        }

        public async Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            Process? process;
            lock (_gate)
            {
                if (!_running)
                {
                    return;
                }

                _stopped = true;
                process = _process;
            }

            if (process is null)
            {
                MarkExited(null);
                return;
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // The process may have exited between the check and the kill.
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                MarkExited(ReadExitCode(process));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The process did not exit within the grace period; it was already sent a kill request.
            }
            catch (InvalidOperationException)
            {
                // The process exited (or the handle was detached) while we waited; the job is already marked stopped.
            }
        }

        public void Dispose()
        {
            Process? process;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_running)
                {
                    _stopped = true;
                }

                _running = false;
                _endedAt ??= DateTime.UtcNow;
                process = _process;
                _process = null;
            }

            if (process is null)
            {
                return;
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Best-effort shutdown kill: the process may have exited or denied termination; disposal still proceeds.
            }

            try
            {
                // Give a just-killed process a brief moment to actually exit before disposing the
                // handle out from under its async output readers; bounded so shutdown cannot hang.
                if (!process.HasExited)
                {
                    process.WaitForExit(500);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or ObjectDisposedException)
            {
                // Best-effort wait during shutdown; never let handle-state errors prevent disposal.
            }

            DisposeProcess(process);
        }
    }
}

/// <summary>
/// Starts a long-running program in the background inside the workspace after explicit user approval and returns a
/// job id that job_output and job_stop can address.
/// </summary>
public sealed class JobStartTool(BackgroundJobManager jobs) : ToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "command", "arguments", "working_directory", "label",
    };

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "job_start",
        Description = "Start a long-running executable (dev server, watcher, GUI app) in the background inside the workspace and return a job id. Requires explicit user approval, like run_command. Read its output with job_output and stop it with job_stop.",
        ParametersSchemaJson = """
        {
          "type": "object",
          "properties": {
            "command": {
              "type": "string",
              "description": "Executable name or path only, without arguments (for example, 'dotnet' or 'npm'). Do not put a whole command line or shell syntax here."
            },
            "arguments": {
              "type": "string",
              "description": "Optional arguments passed to the executable (for example, 'run --project src/App'). Do not repeat the executable name and do not use shell operators such as &&, |, >, < or ;."
            },
            "working_directory": {
              "type": "string",
              "description": "Optional working directory relative to the workspace root. Defaults to the workspace root."
            },
            "label": {
              "type": "string",
              "description": "Optional short human-readable label shown in job listings (for example, 'dev server')."
            }
          },
          "required": ["command"],
          "additionalProperties": false
        }
        """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("command", out var command, out error)
            || !args.TryGetString("arguments", out _, out error)
            || !args.TryGetString("working_directory", out _, out error)
            || !args.TryGetString("label", out var label, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'command' is required and must be a non-empty string.");
        }

        if (label is { Length: > 100 })
        {
            return ToolArgumentValidationResult.Invalid("Argument 'label' must be at most 100 characters.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var jsonArgs = new JsonArguments(arguments);
        jsonArgs.TryGetString("command", out var rawCommand, out _);
        jsonArgs.TryGetString("arguments", out var rawArgs, out _);
        jsonArgs.TryGetString("label", out var label, out _);
        if (!RunCommandInvocationParser.TryParse(rawCommand!, rawArgs ?? string.Empty, out var invocation, out var commandError)
            || invocation is null)
        {
            return ToolResult.Fail("unsupported_command_syntax", commandError ?? RunCommandInvocationParser.ShellSyntaxGuidance);
        }

        var command = invocation.Executable;
        var args = invocation.Arguments;
        var workingDirectory = context.WorkspaceRoot;
        if (jsonArgs.TryGetString("working_directory", out var rawWorkingDirectory, out _)
            && !string.IsNullOrWhiteSpace(rawWorkingDirectory))
        {
            var resolved = new WorkspacePathResolver(context.WorkspaceRoot, context.AllowOutsideWorkspace).Resolve(rawWorkingDirectory.Trim());
            if (File.Exists(resolved) && !Directory.Exists(resolved))
            {
                return ToolResult.Fail("not_a_directory", $"Working directory '{rawWorkingDirectory}' is a file, not a directory.");
            }

            if (!Directory.Exists(resolved))
            {
                return ToolResult.Fail("not_found", $"Working directory '{rawWorkingDirectory}' was not found.");
            }

            workingDirectory = resolved;
        }

        var commandLine = string.IsNullOrWhiteSpace(args) ? command : $"{command} {args}";
        var request = new ToolApprovalRequest
        {
            ToolName = Definition.Name,
            Operation = $"Start background job: {commandLine}",
            Path = workingDirectory,
            CommandLine = commandLine,
            Details = $"Working directory: {workingDirectory}\n" +
                "This starts a long-running external program in the background. It keeps running until job_stop is called or MOSMOS exits. " +
                "Approve only a command you understand; it runs with your user permissions.",
        };

        ToolApprovalDecision decision;
        if (context.PermissionDecision?.Verdict == ToolPermissionVerdict.Allow)
        {
            decision = ToolApprovalDecision.Allow;
        }
        else if (context.ApprovalHandler is null)
        {
            decision = ToolApprovalDecision.Deny("No approval handler is available, so background jobs are denied by default.");
        }
        else
        {
            try
            {
                decision = await context.ApprovalHandler(request, cancellationToken).ConfigureAwait(false)
                    ?? ToolApprovalDecision.Deny("The approval handler returned no decision.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                decision = ToolApprovalDecision.Deny($"The approval request failed: {ex.Message}");
            }
        }

        if (!decision.Approved)
        {
            return ToolResult.Fail("approval_denied", decision.Reason ?? "Starting the background job was not approved by the user.");
        }

        var started = jobs.Start(context.WorkspaceRoot, command, args, workingDirectory, label);
        if (!started.Success)
        {
            return ToolResult.Fail("start_failed", started.Error ?? $"Could not start '{command}'.");
        }

        var content =
            $"Started background job {started.JobId} (PID {started.ProcessId}).\n" +
            $"Command: {commandLine}\n" +
            $"Working directory: {workingDirectory}\n" +
            $"Use job_output with job_id \"{started.JobId}\" to read its output and job_stop to stop it. Stop jobs you no longer need.";
        return ToolResult.Ok(content, $"Started {started.JobId}: {commandLine}");
    }
}

/// <summary>Reads new output from a background job, optionally waiting up to 30 seconds for more output.</summary>
public sealed class JobOutputTool(BackgroundJobManager jobs) : ToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "job_id", "wait_seconds", "max_chars",
    };

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "job_output",
        Description = "Read new output from a background job started with job_start. Returns the job status (running or exited with code), elapsed time and any output produced since the previous read. Use wait_seconds (0-30) to wait for new output.",
        ParametersSchemaJson = """
        {
          "type": "object",
          "properties": {
            "job_id": {
              "type": "string",
              "description": "The job id returned by job_start (for example, 'job-1')."
            },
            "wait_seconds": {
              "type": "integer",
              "description": "Optional seconds to wait for new output before returning (0-30). Defaults to 0."
            },
            "max_chars": {
              "type": "integer",
              "description": "Optional maximum characters of output to return (500-16000). Defaults to 8000."
            }
          },
          "required": ["job_id"],
          "additionalProperties": false
        }
        """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("job_id", out var jobId, out error)
            || !args.TryGetInt("wait_seconds", 0, out var waitSeconds, out error)
            || !args.TryGetInt("max_chars", 8000, out var maxChars, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (string.IsNullOrWhiteSpace(jobId))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'job_id' is required and must be a non-empty string.");
        }

        if (waitSeconds is < 0 or > 30)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'wait_seconds' must be an integer between 0 and 30.");
        }

        if (maxChars is < 500 or > 16_000)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'max_chars' must be an integer between 500 and 16000.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("job_id", out var rawJobId, out _);
        args.TryGetInt("wait_seconds", 0, out var waitSeconds, out _);
        args.TryGetInt("max_chars", 8000, out var maxChars, out _);

        var result = await jobs
            .ReadOutputAsync(rawJobId!.Trim(), waitSeconds, maxChars, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Found || result.Snapshot is null)
        {
            var active = result.ActiveJobIds.Count == 0 ? "(none)" : string.Join(", ", result.ActiveJobIds);
            return ToolResult.Fail("unknown_job", $"No background job '{rawJobId}' exists. Known jobs: {active}.");
        }

        var snapshot = result.Snapshot;
        var status = snapshot.Running
            ? "running"
            : snapshot.Stopped
                ? $"stopped (exit code {snapshot.ExitCode?.ToString() ?? "unknown"})"
                : snapshot.ExitCode is { } code
                    ? $"exited with code {code}"
                    : "exited";

        var builder = new StringBuilder();
        builder.Append($"Job {result.JobId}: {status}; elapsed {snapshot.Elapsed.TotalSeconds:0.0}s");
        if (snapshot.ProcessId > 0)
        {
            builder.Append($"; PID {snapshot.ProcessId}");
        }

        if (snapshot.Label is not null)
        {
            builder.Append($"; label: {snapshot.Label}");
        }

        builder.AppendLine();
        if (snapshot.EarlierOutputDropped)
        {
            builder.AppendLine("[Earlier output was dropped because the job output buffer overflowed.]");
        }

        if (snapshot.Output.Length == 0)
        {
            builder.AppendLine(snapshot.Running ? "(no new output yet)" : "(no new output)");
        }
        else
        {
            if (snapshot.HasMoreOutput)
            {
                builder.AppendLine($"[showing {snapshot.Output.Length:N0} character(s); more output is buffered — call job_output again to read the rest]");
            }

            builder.Append(snapshot.Output.TrimEnd());
        }

        var output = builder.ToString().TrimEnd();
        var summary = $"Job {result.JobId}: {status}";
        return snapshot.Running || snapshot.Stopped || snapshot.ExitCode == 0
            ? ToolResult.Ok(output, summary)
            : ToolResult.Fail("job_failed", output);
    }
}

/// <summary>Stops a running background job started with job_start and kills its process tree.</summary>
public sealed class JobStopTool(BackgroundJobManager jobs) : ToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal) { "job_id" };

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "job_stop",
        Description = "Stop a background job started with job_start and terminate its process tree. Safe to call on a job that already exited.",
        ParametersSchemaJson = """
        {
          "type": "object",
          "properties": {
            "job_id": {
              "type": "string",
              "description": "The job id returned by job_start (for example, 'job-1')."
            }
          },
          "required": ["job_id"],
          "additionalProperties": false
        }
        """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("job_id", out var jobId, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (string.IsNullOrWhiteSpace(jobId))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'job_id' is required and must be a non-empty string.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("job_id", out var rawJobId, out _);
        var jobId = rawJobId!.Trim();
        var (found, stopped, exitCode) = await jobs.StopAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (!found)
        {
            var active = jobs.ActiveJobIds;
            var list = active.Count == 0 ? "(none)" : string.Join(", ", active);
            return ToolResult.Fail("unknown_job", $"No background job '{jobId}' exists. Known jobs: {list}.");
        }

        if (!stopped)
        {
            return ToolResult.Fail("stop_timeout", $"Background job '{jobId}' did not exit within 5 seconds after a kill request.");
        }

        var content = $"Background job '{jobId}' is no longer running (exit code {exitCode?.ToString() ?? "unknown"}).";
        return ToolResult.Ok(content, $"Stopped {jobId}");
    }
}
