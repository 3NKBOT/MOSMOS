namespace MOSMOS.Models;

/// <summary>
/// Request to execute a process within an authorized workspace directory.
/// </summary>
public sealed record ProcessExecutionRequest
{
    public required string FileName { get; init; }
    public string Arguments { get; init; } = string.Empty;
    public required string WorkingDirectory { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(300);
    public int MaxOutputCharacters { get; init; } = 12_000;

    /// <summary>Optional file path that receives the complete, untruncated output while the returned result stays bounded.</summary>
    public string? FullOutputLogPath { get; init; }

    /// <summary>Optional live callback invoked for each output line while the process runs.</summary>
    public Action<ProcessOutputChunk>? OnOutput { get; init; }
}

/// <summary>One line of process output delivered while the process is still running.</summary>
public sealed record ProcessOutputChunk(string Text, bool IsError);

/// <summary>
/// Result of a bounded process execution.
/// </summary>
public sealed record ProcessExecutionResult
{
    public int ExitCode { get; init; }
    public string StandardOutput { get; init; } = string.Empty;
    public string StandardError { get; init; } = string.Empty;
    public bool OutputTruncated { get; init; }

    /// <summary>Path of the full-output log when one was requested and written; null otherwise.</summary>
    public string? FullOutputLogPath { get; init; }

    public bool TimedOut { get; init; }
    public bool Cancelled { get; init; }
    public TimeSpan Elapsed { get; init; }
    public string? ErrorMessage { get; init; }

    public bool Succeeded => !TimedOut && !Cancelled && ErrorMessage is null && ExitCode == 0;
}
