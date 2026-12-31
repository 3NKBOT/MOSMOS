using System.Diagnostics;
using System.Text;

namespace MOSMOS.Tools.Checkpoints;

public sealed record GitCommandResult(int ExitCode, string StandardOutput, string StandardError)
{
    public string TrimmedOutput => StandardOutput.Trim();

    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs the Git executable without a shell (arguments are passed one by one, never interpolated).</summary>
public interface IGitCommandRunner
{
    bool IsAvailable { get; }

    Task<GitCommandResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
}

/// <summary>
/// Locates and runs Git. Only read-only inspection commands and <c>stash create</c> are issued by MOSMOS; this
/// runner has no shell and never runs commit, push, reset, clean or checkout.
/// </summary>
public sealed class GitProcessRunner : IGitCommandRunner
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);
    private static readonly Lazy<string?> ResolvedGitPath = new(FindGit, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly string? _gitPath;

    public GitProcessRunner()
        : this(ResolvedGitPath.Value)
    {
    }

    public GitProcessRunner(string? gitExecutablePath)
    {
        _gitPath = string.IsNullOrWhiteSpace(gitExecutablePath) ? null : gitExecutablePath;
    }

    public bool IsAvailable => _gitPath is not null;

    public async Task<GitCommandResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (_gitPath is null)
        {
            return new GitCommandResult(-1, string.Empty, "Git executable was not found.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _gitPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Neutralize repo-controlled config that could execute code (fsmonitor, pager) before any approval.
        startInfo.Environment["GIT_PAGER"] = "cat";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("core.fsmonitor=false");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("core.pager=cat");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("pager=false");

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new GitCommandResult(-1, string.Empty, "Git process could not be started.");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new GitCommandResult(-1, string.Empty, $"Git could not be started: {ex.Message}");
        }

        using var timeoutCts = new CancellationTokenSource(CommandTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return new GitCommandResult(-1, string.Empty, $"Git command timed out after {CommandTimeout.TotalSeconds:0} seconds.");
        }

        var stdout = await SafeReadAsync(stdoutTask).ConfigureAwait(false);
        var stderr = await SafeReadAsync(stderrTask).ConfigureAwait(false);
        return new GitCommandResult(process.ExitCode, stdout, stderr);
    }

    private static async Task<string> SafeReadAsync(Task<string> readTask)
    {
        try
        {
            return await readTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The process already exited or cannot be killed; the timeout result is returned either way.
        }
    }

    private static string? FindGit()
    {
        var configured = Environment.GetEnvironmentVariable("MOSMOS_GIT_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        var fileName = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore malformed PATH entries.
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "cmd", "git.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", "git.exe"),
                @"C:\Program Files\Git\bin\git.exe",
            };

            foreach (var candidate in candidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
