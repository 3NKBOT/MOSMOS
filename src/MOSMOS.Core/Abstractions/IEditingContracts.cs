namespace MOSMOS.Core.Abstractions;

/// <summary>Per-user application data locations that MOSMOS owns (settings, logs, and editing stores).</summary>
public interface IApplicationDataPaths
{
    /// <summary>Absolute root directory. Nothing in an authorized workspace is stored here.</summary>
    string RootDirectory { get; }
}

/// <summary>
/// Mandatory verification hook used by the agent loop before it accepts a final answer after file modifications.
/// Implemented by the editing engine; Core only depends on this contract.
/// </summary>
public interface IChangeVerifier
{
    Task<MOSMOS.Models.ChangeVerificationResult> VerifyTaskChangesAsync(
        string workspaceRoot,
        string taskId,
        CancellationToken cancellationToken = default);
}
