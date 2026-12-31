using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace MOSMOS.Tools;

public sealed record WorkspaceExplorerEntry(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long SizeBytes);

public sealed record WorkspaceTreeResult(
    bool Success,
    string Directory,
    IReadOnlyList<WorkspaceExplorerEntry> Entries,
    int SkippedCount,
    bool Truncated = false,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record WorkspaceSearchRequest(
    string Query,
    string? Path = null,
    string? FilePattern = null,
    bool CaseSensitive = false,
    bool UseRegex = false,
    bool IncludeIgnored = false,
    int MaxResults = 100);

public sealed record WorkspaceSearchMatch(
    string RelativePath,
    int Line,
    int Column,
    string Text);

public sealed record WorkspaceSearchResult(
    bool Success,
    IReadOnlyList<WorkspaceSearchMatch> Matches,
    int ScannedFiles,
    int SkippedFiles,
    bool Truncated = false,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Read-only workspace browsing and text search used by the desktop productivity panels. All paths go through
/// <see cref="WorkspacePathResolver"/>; enumeration never follows links, ignores noise folders by default, and skips
/// binary files and files larger than 1 MB.
/// </summary>
public sealed class WorkspaceExplorerService
{
    public const int MaximumDirectoryEntries = 500;
    public const int MaximumSearchResults = 200;
    public const int MaximumScannedFiles = 5000;
    public const int MaximumQueryLength = 500;
    public const int MaximumSnippetLength = 240;

    public async Task<WorkspaceTreeResult> ListDirectoryAsync(
        string workspaceRoot,
        string? relativePath = null,
        bool includeIgnored = false,
        CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var resolver = new WorkspacePathResolver(workspaceRoot);
            var display = NormalizeDisplay(relativePath);
            var directory = resolver.Resolve(display);
            if (File.Exists(directory))
            {
                return FailureTree(display, "not_a_directory", $"'{display}' is a file, not a directory.");
            }

            if (!Directory.Exists(directory))
            {
                return FailureTree(display, "not_found", $"Directory '{display}' was not found in the workspace.");
            }

            var skipped = 0;
            var entries = new List<WorkspaceExplorerEntry>();
            var truncated = false;
            var directories = WorkspaceEnumeration.EnumerateDirectories(directory, includeIgnored, ref skipped);
            foreach (var child in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entries.Count >= MaximumDirectoryEntries)
                {
                    truncated = true;
                    break;
                }

                entries.Add(new WorkspaceExplorerEntry(
                    Path.GetFileName(child),
                    WorkspaceEnumeration.ToRelative(resolver.Root, child),
                    IsDirectory: true,
                    SizeBytes: 0));
            }

            if (!truncated)
            {
                var files = WorkspaceEnumeration.EnumerateFiles(directory, ref skipped);
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entries.Count >= MaximumDirectoryEntries)
                    {
                        truncated = true;
                        break;
                    }

                    long size = 0;
                    try
                    {
                        size = new FileInfo(file).Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        skipped++;
                    }

                    entries.Add(new WorkspaceExplorerEntry(
                        Path.GetFileName(file),
                        WorkspaceEnumeration.ToRelative(resolver.Root, file),
                        IsDirectory: false,
                        SizeBytes: size));
                }
            }

            var relativeDirectory = string.Equals(directory, resolver.Root, StringComparison.OrdinalIgnoreCase)
                ? "."
                : WorkspaceEnumeration.ToRelative(resolver.Root, directory);
            return new WorkspaceTreeResult(true, relativeDirectory, entries, skipped, truncated);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WorkspaceAccessException ex)
        {
            return FailureTree(NormalizeDisplay(relativePath), "access_denied", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return FailureTree(NormalizeDisplay(relativePath), "io_error", $"Could not read the directory: {ex.Message}");
        }
    }

    public async Task<WorkspaceSearchResult> SearchAsync(
        string workspaceRoot,
        WorkspaceSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var query = request.Query ?? string.Empty;
        if (query.Length == 0)
        {
            return FailureSearch("invalid_arguments", "Enter text to search for.");
        }

        if (query.Length > MaximumQueryLength)
        {
            return FailureSearch("invalid_arguments", $"Search text must be {MaximumQueryLength} characters or fewer.");
        }

        var filePattern = string.IsNullOrWhiteSpace(request.FilePattern) ? null : request.FilePattern.Trim();
        if (filePattern is not null
            && (filePattern.Contains('/') || filePattern.Contains('\\') || filePattern.Contains("..", StringComparison.Ordinal)))
        {
            return FailureSearch("invalid_arguments", "File pattern must be a name such as '*.cs' without folders or '..'.");
        }

        Regex? regex = null;
        if (request.UseRegex)
        {
            try
            {
                regex = new Regex(
                    query,
                    RegexOptions.CultureInvariant | (request.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase),
                    TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException ex)
            {
                return FailureSearch("invalid_arguments", $"Invalid regular expression: {ex.Message}");
            }
        }

        var displayPath = string.IsNullOrWhiteSpace(request.Path) ? "." : request.Path.Trim();
        WorkspacePathResolver resolver;
        string start;
        try
        {
            resolver = new WorkspacePathResolver(workspaceRoot);
            start = resolver.Resolve(displayPath);
        }
        catch (WorkspaceAccessException ex)
        {
            return FailureSearch("access_denied", ex.Message);
        }

        var isFile = File.Exists(start);
        if (!isFile && !Directory.Exists(start))
        {
            return FailureSearch("not_found", $"Path '{displayPath}' was not found in the workspace.");
        }

        var maxResults = Math.Clamp(request.MaxResults, 1, MaximumSearchResults);
        var comparison = request.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matches = new List<WorkspaceSearchMatch>();
        var scanned = 0;
        var skipped = 0;
        var truncated = false;
        var regexTimedOut = false;
        var scanLimitReached = false;

        async Task SearchFileAsync(string file)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PatternMismatch(filePattern, file))
            {
                return;
            }

            FileInfo info;
            try
            {
                info = new FileInfo(file);
                if (info.Length > WorkspaceEnumeration.MaximumTextFileBytes)
                {
                    skipped++;
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                skipped++;
                return;
            }

            try
            {
                if (await WorkspaceEnumeration.IsBinaryAsync(file, cancellationToken).ConfigureAwait(false))
                {
                    skipped++;
                    return;
                }

                var lines = await File.ReadAllLinesAsync(file, cancellationToken).ConfigureAwait(false);
                scanned++;
                if (scanned > MaximumScannedFiles)
                {
                    scanLimitReached = true;
                    truncated = true;
                    return;
                }

                var relative = WorkspaceEnumeration.ToRelative(resolver.Root, file);
                for (var index = 0; index < lines.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var line = lines[index];
                    int column;
                    if (regex is not null)
                    {
                        Match match;
                        try
                        {
                            match = regex.Match(line);
                        }
                        catch (RegexMatchTimeoutException)
                        {
                            regexTimedOut = true;
                            return;
                        }

                        if (!match.Success)
                        {
                            continue;
                        }

                        column = match.Index + 1;
                    }
                    else
                    {
                        var found = line.IndexOf(query, comparison);
                        if (found < 0)
                        {
                            continue;
                        }

                        column = found + 1;
                    }

                    matches.Add(new WorkspaceSearchMatch(relative, index + 1, column, Snippet(line)));
                    if (matches.Count >= maxResults)
                    {
                        truncated = true;
                        return;
                    }

                    if (scanLimitReached)
                    {
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                skipped++;
            }
        }

        async Task SearchDirectoryAsync(string directory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scanLimitReached)
            {
                return;
            }

            var childDirectories = WorkspaceEnumeration.EnumerateDirectories(directory, request.IncludeIgnored, ref skipped);
            var childFiles = WorkspaceEnumeration.EnumerateFiles(directory, ref skipped);
            foreach (var file in childFiles)
            {
                await SearchFileAsync(file).ConfigureAwait(false);
                if (truncated || regexTimedOut || scanLimitReached)
                {
                    return;
                }
            }

            foreach (var childDirectory in childDirectories)
            {
                await SearchDirectoryAsync(childDirectory).ConfigureAwait(false);
                if (truncated || regexTimedOut || scanLimitReached)
                {
                    return;
                }
            }
        }

        if (isFile)
        {
            if (!PatternMismatch(filePattern, start))
            {
                await SearchFileAsync(start).ConfigureAwait(false);
            }
        }
        else
        {
            await SearchDirectoryAsync(start).ConfigureAwait(false);
        }

        if (regexTimedOut)
        {
            return new WorkspaceSearchResult(
                false,
                [],
                scanned,
                skipped,
                Truncated: true,
                ErrorCode: "search_timeout",
                ErrorMessage: "The regular expression took too long to evaluate. Simplify the pattern or search a narrower folder.");
        }

        return new WorkspaceSearchResult(true, matches, scanned, skipped, truncated);
    }

    private static bool PatternMismatch(string? pattern, string file) =>
        pattern is not null && !FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(file), ignoreCase: true);

    private static string Snippet(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length <= MaximumSnippetLength)
        {
            return trimmed;
        }

        return string.Concat(trimmed.AsSpan(0, MaximumSnippetLength), "…");
    }

    private static string NormalizeDisplay(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "." : path.Trim();

    private static WorkspaceTreeResult FailureTree(string directory, string code, string message) =>
        new(false, directory, [], 0, false, code, message);

    private static WorkspaceSearchResult FailureSearch(string code, string message) =>
        new(false, [], 0, 0, false, code, message);
}
