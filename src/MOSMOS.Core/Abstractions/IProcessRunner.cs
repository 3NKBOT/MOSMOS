using MOSMOS.Models;

namespace MOSMOS.Core.Abstractions;

/// <summary>
/// Executes external processes with bounded output, timeouts, and cancellation.
/// </summary>
public interface IProcessRunner
{
    Task<ProcessExecutionResult> RunAsync(
        ProcessExecutionRequest request,
        CancellationToken cancellationToken = default);
}
