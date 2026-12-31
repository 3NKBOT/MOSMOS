using MOSMOS.Infrastructure.Processes;
using MOSMOS.Models;
using MOSMOS.Tests.Tools;

namespace MOSMOS.Tests.Infrastructure;

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task RunAsync_ValidCommand_ReturnsStdoutAndZeroExitCode()
    {
        using var dir = new TempDirectory();
        var runner = new ProcessRunner();

        var result = await runner.RunAsync(new ProcessExecutionRequest
        {
            FileName = "dotnet",
            Arguments = "--version",
            WorkingDirectory = dir.Path,
            Timeout = TimeSpan.FromSeconds(30),
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.StandardOutput));
    }

    [Fact]
    public async Task RunAsync_StreamsOutputLinesWhileRunning()
    {
        using var dir = new TempDirectory();
        var chunks = new List<ProcessOutputChunk>();

        var result = await new ProcessRunner().RunAsync(new ProcessExecutionRequest
        {
            FileName = "dotnet",
            Arguments = "--version",
            WorkingDirectory = dir.Path,
            Timeout = TimeSpan.FromSeconds(30),
            OnOutput = chunk =>
            {
                lock (chunks)
                {
                    chunks.Add(chunk);
                }
            },
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Contains(chunks, chunk =>
            !chunk.IsError
            && chunk.Text.Trim().Length > 0
            && result.StandardOutput.Contains(chunk.Text.Trim(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_StreamsStandardErrorLines()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDirectory();
        var chunks = new List<ProcessOutputChunk>();

        var result = await new ProcessRunner().RunAsync(new ProcessExecutionRequest
        {
            FileName = "cmd.exe",
            Arguments = "/c echo stream-error 1>&2",
            WorkingDirectory = dir.Path,
            Timeout = TimeSpan.FromSeconds(30),
            OnOutput = chunk =>
            {
                lock (chunks)
                {
                    chunks.Add(chunk);
                }
            },
        });

        Assert.False(result.TimedOut, result.ErrorMessage);
        Assert.Contains(chunks, chunk => chunk.IsError && chunk.Text.Contains("stream-error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_WithFullOutputLogPath_WritesCompleteOutputWhenPreviewIsTruncated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDirectory();
        var logPath = Path.Combine(dir.Path, ".mosmos", "tool-output", "run.log");

        var result = await new ProcessRunner().RunAsync(new ProcessExecutionRequest
        {
            FileName = "cmd.exe",
            Arguments = "/c for /L %i in (1,1,200) do @echo line-%i",
            WorkingDirectory = dir.Path,
            Timeout = TimeSpan.FromSeconds(30),
            MaxOutputCharacters = 1024,
            FullOutputLogPath = logPath,
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(result.OutputTruncated);
        Assert.Equal(logPath, result.FullOutputLogPath);
        var full = await File.ReadAllTextAsync(logPath);
        Assert.Contains("line-1\r\n", full, StringComparison.Ordinal);
        Assert.Contains("line-200", full, StringComparison.Ordinal);
        Assert.DoesNotContain("line-200", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_MissingWorkingDirectory_ReturnsError()
    {
        var runner = new ProcessRunner();
        var missingPath = Path.Combine(Path.GetTempPath(), "mosmos-missing-" + Guid.NewGuid().ToString("N"));

        var result = await runner.RunAsync(new ProcessExecutionRequest
        {
            FileName = "dotnet",
            Arguments = "--version",
            WorkingDirectory = missingPath,
        });

        Assert.False(result.Succeeded);
        Assert.Contains("does not exist", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }
}
