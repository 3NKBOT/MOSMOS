using System.Diagnostics;
using System.Text;
using MOSMOS.Core.Abstractions;
using MOSMOS.Models;

namespace MOSMOS.Infrastructure.Processes;

/// <summary>
/// Executes external processes with bounded output, timeouts, and process-tree cancellation.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    public async Task<ProcessExecutionResult> RunAsync(
        ProcessExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.FileName))
        {
            return new ProcessExecutionResult
            {
                ExitCode = -1,
                ErrorMessage = "Process file name cannot be empty.",
            };
        }

        if (string.IsNullOrWhiteSpace(request.WorkingDirectory) || !Directory.Exists(request.WorkingDirectory))
        {
            return new ProcessExecutionResult
            {
                ExitCode = -1,
                ErrorMessage = $"Working directory does not exist: '{request.WorkingDirectory}'.",
            };
        }

        var stopwatch = Stopwatch.StartNew();
        var maxChars = Math.Max(1024, request.MaxOutputCharacters);
        var stdout = new BoundedStringBuilder(maxChars);
        var stderr = new BoundedStringBuilder(maxChars);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = request.FileName,
                Arguments = request.Arguments ?? string.Empty,
                WorkingDirectory = request.WorkingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            },
            EnableRaisingEvents = true,
        };

        var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputLock = new object();
        FullOutputLog? outputLog = null;

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                stdoutDone.TrySetResult();
            }
            else
            {
                outputLog?.WriteLine(string.Empty, e.Data);
                if (stdout.AppendLine(e.Data))
                {
                    NotifyOutput(request, outputLock, e.Data, isError: false);
                }
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                stderrDone.TrySetResult();
            }
            else
            {
                outputLog?.WriteLine("[stderr] ", e.Data);
                if (stderr.AppendLine(e.Data))
                {
                    NotifyOutput(request, outputLock, e.Data, isError: true);
                }
            }
        };

        try
        {
            if (!process.Start())
            {
                return new ProcessExecutionResult
                {
                    ExitCode = -1,
                    Elapsed = stopwatch.Elapsed,
                    ErrorMessage = $"Failed to start process '{request.FileName}'.",
                };
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new ProcessExecutionResult
            {
                ExitCode = -1,
                Elapsed = stopwatch.Elapsed,
                ErrorMessage = $"Failed to start '{request.FileName}': {ex.Message}",
            };
        }

        outputLog = new FullOutputLog(request.FullOutputLogPath, outputLock);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = request.Timeout > TimeSpan.Zero
            ? new CancellationTokenSource(request.Timeout)
            : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var timedOut = false;
        var cancelled = false;

        try
        {
            try
            {
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                // Bound the drain wait: a grandchild that keeps stdout/stderr open after the parent
                // exits would otherwise hang this call forever, beyond any timeout/cancellation.
                // When the pipes close normally EOF arrives promptly and all buffered output is kept.
                await DrainBoundedAsync(
                    Task.WhenAll(stdoutDone.Task, stderrDone.Task),
                    TimeSpan.FromSeconds(2),
                    linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                }
                else
                {
                    timedOut = true;
                }

                TryKillTree(process);
                // Briefly wait for output already in flight after the kill, but never hang on it:
                // the linked token is already cancelled, so race against a plain short delay.
                await DrainBoundedAsync(
                    Task.WhenAll(stdoutDone.Task, stderrDone.Task),
                    TimeSpan.FromSeconds(1),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            outputLog.Dispose();
        }

        stopwatch.Stop();

        return new ProcessExecutionResult
        {
            ExitCode = timedOut || cancelled ? -1 : process.ExitCode,
            StandardOutput = stdout.ToString(),
            StandardError = stderr.ToString(),
            OutputTruncated = stdout.Truncated || stderr.Truncated,
            FullOutputLogPath = outputLog.FilePath,
            TimedOut = timedOut,
            Cancelled = cancelled,
            Elapsed = stopwatch.Elapsed,
            ErrorMessage = timedOut
                ? $"Process timed out after {request.Timeout.TotalSeconds:0.#}s."
                : cancelled
                    ? "Process execution was cancelled."
                    : null,
        };
    }

    private sealed class FullOutputLog : IDisposable
    {
        private readonly object _lock;
        private StreamWriter? _writer;

        public FullOutputLog(string? path, object outputLock)
        {
            _lock = outputLock;
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                _writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                FilePath = path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                _writer = null;
            }
        }

        public string? FilePath { get; }

        public void WriteLine(string prefix, string line)
        {
            lock (_lock)
            {
                if (_writer is null)
                {
                    return;
                }

                try
                {
                    if (prefix.Length > 0)
                    {
                        _writer.Write(prefix);
                    }

                    _writer.WriteLine(line);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    CloseLocked();
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                CloseLocked();
            }
        }

        private void CloseLocked()
        {
            if (_writer is null)
            {
                return;
            }

            try
            {
                _writer.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The child may already have closed its stdin; release the writer either way.
            }

            _writer = null;
        }
    }

    private static void NotifyOutput(ProcessExecutionRequest request, object outputLock, string line, bool isError)
    {
        if (request.OnOutput is null || line.Length == 0)
        {
            return;
        }

        try
        {
            lock (outputLock)
            {
                request.OnOutput(new ProcessOutputChunk(line, isError));
            }
        }
        catch
        {
            // A progress callback must never abort output collection.
        }
    }

    private static async Task DrainBoundedAsync(Task drain, TimeSpan grace, CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(drain, Task.Delay(grace, cancellationToken)).ConfigureAwait(false);
        if (completed == drain)
        {
            await drain.ConfigureAwait(false);
        }
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort process tree termination.
        }
    }

    private sealed class BoundedStringBuilder(int maxCharacters)
    {
        private readonly StringBuilder _builder = new();
        private readonly object _lock = new();

        public bool Truncated { get; private set; }

        public bool AppendLine(string line)
        {
            lock (_lock)
            {
                if (_builder.Length >= maxCharacters)
                {
                    Truncated = true;
                    return false;
                }

                var remaining = maxCharacters - _builder.Length;
                if (line.Length + 1 <= remaining)
                {
                    _builder.AppendLine(line);
                    return true;
                }

                _builder.Append(line.AsSpan(0, Math.Max(0, remaining)));
                Truncated = true;
                return false;
            }
        }

        public override string ToString()
        {
            lock (_lock)
            {
                return _builder.ToString();
            }
        }
    }
}
