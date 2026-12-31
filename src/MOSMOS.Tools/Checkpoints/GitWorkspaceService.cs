using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Tools.Checkpoints;

/// <summary>Read-only Git workspace inspection and the commit-free snapshot object used by Git-aware checkpoints.</summary>
public interface IGitWorkspaceService
{
    bool IsGitAvailable { get; }

    Task<GitWorkspaceStatus> InspectAsync(string workspaceRoot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a dangling snapshot object with <c>git stash create</c> (no commit, branch, ref, index or working tree
    /// change) and returns its object id, or null when Git cannot produce one.
    /// </summary>
    Task<string?> TryCreateSnapshotAsync(string workspaceRoot, string label, CancellationToken cancellationToken = default);
}

/// <summary>
/// Git integration limited to inspection and snapshot objects. MOSMOS never commits, pushes, resets, cleans or
/// checks out through this service, so user commits and unrelated working-tree modifications are never disturbed.
/// </summary>
public sealed class GitWorkspaceService : IGitWorkspaceService
{
    private readonly IGitCommandRunner _runner;
    private readonly ILogger<GitWorkspaceService> _logger;

    public GitWorkspaceService(IGitCommandRunner runner, ILogger<GitWorkspaceService> logger)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsGitAvailable => _runner.IsAvailable;

    public async Task<GitWorkspaceStatus> InspectAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        if (!_runner.IsAvailable)
        {
            return new GitWorkspaceStatus
            {
                IsGitAvailable = false,
                IsRepository = false,
                Error = "Git executable was not found; local backup checkpoints are used instead.",
            };
        }

        try
        {
            var inside = await _runner.RunAsync(workspaceRoot, ["rev-parse", "--is-inside-work-tree"], cancellationToken).ConfigureAwait(false);
            if (!inside.Succeeded || !string.Equals(inside.TrimmedOutput, "true", StringComparison.OrdinalIgnoreCase))
            {
                return new GitWorkspaceStatus
                {
                    IsGitAvailable = true,
                    IsRepository = false,
                };
            }

            var branchResult = await _runner.RunAsync(workspaceRoot, ["symbolic-ref", "--short", "-q", "HEAD"], cancellationToken).ConfigureAwait(false);
            var headResult = await _runner.RunAsync(workspaceRoot, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false);
            var statusResult = await _runner.RunAsync(workspaceRoot, ["status", "--porcelain"], cancellationToken).ConfigureAwait(false);

            var branch = branchResult.Succeeded && branchResult.TrimmedOutput.Length > 0
                ? branchResult.TrimmedOutput
                : "detached";
            var head = headResult.Succeeded && headResult.TrimmedOutput.Length > 0 ? headResult.TrimmedOutput : null;
            var changed = ParsePorcelain(statusResult.Succeeded ? statusResult.StandardOutput : string.Empty);

            return new GitWorkspaceStatus
            {
                IsGitAvailable = true,
                IsRepository = true,
                Branch = branch,
                Head = head,
                ChangedFiles = changed,
                Error = statusResult.Succeeded ? null : NullIfEmpty(statusResult.StandardError),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Git inspection failed for workspace {WorkspaceRoot}.", workspaceRoot);
            return new GitWorkspaceStatus
            {
                IsGitAvailable = true,
                IsRepository = false,
                Error = $"Git inspection failed: {ex.Message}",
            };
        }
    }

    public async Task<string?> TryCreateSnapshotAsync(string workspaceRoot, string label, CancellationToken cancellationToken = default)
    {
        if (!_runner.IsAvailable)
        {
            return null;
        }

        try
        {
            // `git stash create` writes dangling objects only: no ref, branch, index or working-tree modification.
            var message = string.IsNullOrWhiteSpace(label) ? "MOSMOS checkpoint" : "MOSMOS checkpoint: " + label.Trim();
            var result = await _runner.RunAsync(workspaceRoot, ["stash", "create", message], cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                _logger.LogDebug("git stash create did not produce a snapshot: {Error}", result.StandardError.Trim());
                return null;
            }

            var objectId = result.TrimmedOutput;
            return IsHexObjectId(objectId) ? objectId : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Creating a Git snapshot object failed for workspace {WorkspaceRoot}.", workspaceRoot);
            return null;
        }
    }

    private static List<GitChangedFile> ParsePorcelain(string output)
    {
        var files = new List<GitChangedFile>();
        using var reader = new StringReader(output ?? string.Empty);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length < 4)
            {
                continue;
            }

            var status = line[..2].Trim();
            var path = line[3..].Trim();
            if (path.Length > 0)
            {
                files.Add(new GitChangedFile(status, path));
            }
        }

        return files;
    }

    private static bool IsHexObjectId(string value) =>
        value.Length is >= 7 and <= 64 && value.All(Uri.IsHexDigit);

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
