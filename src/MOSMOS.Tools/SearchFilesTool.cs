using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MOSMOS.Models;

namespace MOSMOS.Tools;

/// <summary>Searches text files for a literal query or regular expression. Read-only.</summary>
public sealed class SearchFilesTool : ToolBase
{
    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "query", "path", "file_pattern", "case_sensitive", "max_results", "include_ignored", "use_regex",
    };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "description": "Text to search for. Treated literally unless use_regex is true." },
            "path": { "type": "string", "description": "File or directory to search under, relative to the workspace root or an absolute path. Defaults to '.'." },
            "file_pattern": { "type": "string", "description": "Optional file name glob such as '*.cs' or '*.json' (wildcards * and ? only, no directory separators)." },
            "case_sensitive": { "type": "boolean", "description": "Match case when true. Defaults to false." },
            "max_results": { "type": "integer", "minimum": 1, "maximum": 200, "description": "Maximum number of matching lines to return. Defaults to 50." },
            "include_ignored": { "type": "boolean", "description": "Also search folders that are skipped by default (.git, node_modules, bin, obj, dist, build and similar). Defaults to false." },
            "use_regex": { "type": "boolean", "description": "Treat query as a .NET regular expression matched against each line. Uses a short per-line timeout. Defaults to false." }
          },
          "required": ["query"],
          "additionalProperties": false
        }
        """;

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "search_files",
        Description = "Search text files for a literal string or a regular expression and return matching 'path:line: text' entries. Skips binary files, files larger than 1 MB, and common build/dependency folders.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("query", out var query, out error)
            || !args.TryGetString("path", out _, out error)
            || !args.TryGetString("file_pattern", out var filePattern, out error)
            || !args.TryGetBool("case_sensitive", false, out var caseSensitive, out error)
            || !args.TryGetInt("max_results", 50, out var maxResults, out error)
            || !args.TryGetBool("include_ignored", false, out _, out error)
            || !args.TryGetBool("use_regex", false, out var useRegex, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (string.IsNullOrEmpty(query))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'query' is required and must be a non-empty string.");
        }

        if (query.Length > 500)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'query' must be 500 characters or fewer.");
        }

        if (!string.IsNullOrWhiteSpace(filePattern)
            && (filePattern.Contains('/') || filePattern.Contains('\\') || filePattern.Contains("..", StringComparison.Ordinal)))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'file_pattern' must be a file name pattern such as '*.cs' and must not contain directory separators or '..'.");
        }

        if (maxResults is < 1 or > 200)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'max_results' must be between 1 and 200.");
        }

        if (useRegex)
        {
            try
            {
                _ = CreateRegex(query, caseSensitive);
            }
            catch (ArgumentException ex)
            {
                return ToolArgumentValidationResult.Invalid($"Argument 'query' is not a valid regular expression: {ex.Message}");
            }
        }

        return ToolArgumentValidationResult.Valid;
    }

    private static Regex CreateRegex(string pattern, bool caseSensitive) =>
        new(
            pattern,
            RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase),
            TimeSpan.FromMilliseconds(250));

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("query", out var query, out _);
        args.TryGetString("path", out var path, out _);
        args.TryGetString("file_pattern", out var filePattern, out _);
        args.TryGetBool("case_sensitive", false, out var caseSensitive, out _);
        args.TryGetInt("max_results", 50, out var maxResults, out _);
        args.TryGetBool("include_ignored", false, out var includeIgnored, out _);
        args.TryGetBool("use_regex", false, out var useRegex, out _);

        var displayPath = string.IsNullOrWhiteSpace(path) ? "." : path.Trim();
        var pattern = string.IsNullOrWhiteSpace(filePattern) ? null : filePattern.Trim();
        var resolver = new WorkspacePathResolver(context.WorkspaceRoot, context.AllowOutsideWorkspace);
        var start = resolver.Resolve(displayPath);

        var isFile = File.Exists(start);
        if (!isFile && !Directory.Exists(start))
        {
            return ToolResult.Fail("not_found", $"Path '{displayPath}' was not found.");
        }

        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var regex = useRegex ? CreateRegex(query!, caseSensitive) : null;
        var results = new List<string>();
        var scanned = 0;
        var skipped = 0;
        var truncated = false;
        var regexTimedOut = false;

        async Task SearchFileAsync(string file)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (pattern is not null && !FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(file), ignoreCase: true))
            {
                return;
            }

            var info = new FileInfo(file);
            if (info.Length > WorkspaceEnumeration.MaximumTextFileBytes)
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
                var relative = resolver.ToRelativeOrAbsolute(file);

                for (var index = 0; index < lines.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var line = lines[index];
                    bool matches;
                    if (regex is not null)
                    {
                        try
                        {
                            matches = regex.IsMatch(line);
                        }
                        catch (RegexMatchTimeoutException)
                        {
                            regexTimedOut = true;
                            return;
                        }
                    }
                    else
                    {
                        matches = line.IndexOf(query!, comparison) >= 0;
                    }

                    if (!matches)
                    {
                        continue;
                    }

                    var snippet = line.Trim();
                    if (snippet.Length > 240)
                    {
                        snippet = snippet[..240] + "…";
                    }

                    results.Add($"{relative}:{index + 1}: {snippet}");
                    if (results.Count >= maxResults)
                    {
                        truncated = true;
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
            var childDirectories = WorkspaceEnumeration.EnumerateDirectories(directory, includeIgnored, ref skipped);
            var childFiles = WorkspaceEnumeration.EnumerateFiles(directory, ref skipped);

            foreach (var file in childFiles)
            {
                await SearchFileAsync(file).ConfigureAwait(false);
                if (truncated)
                {
                    return;
                }
            }

            foreach (var childDirectory in childDirectories)
            {
                await SearchDirectoryAsync(childDirectory).ConfigureAwait(false);
                if (truncated)
                {
                    return;
                }
            }
        }

        if (isFile)
        {
            if (pattern is null || FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(start), ignoreCase: true))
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
            return ToolResult.Fail("search_timeout", "The regular expression took too long to evaluate and was stopped. Simplify the pattern or search a narrower path.");
        }

        var builder = new StringBuilder();
        builder.Append("Search for \"").Append(query).Append("\" under '").Append(displayPath).Append("' (")
            .Append(caseSensitive ? "case-sensitive" : "case-insensitive");
        if (regex is not null)
        {
            builder.Append(", regex");
        }

        if (pattern is not null)
        {
            builder.Append(", pattern ").Append(pattern);
        }

        builder.Append(", ").Append(scanned).Append(" file(s) scanned, ").Append(results.Count).Append(" match(es)):");

        if (results.Count == 0)
        {
            builder.Append("\nNo matches found.");
        }
        else
        {
            foreach (var result in results)
            {
                builder.Append('\n').Append(result);
            }
        }

        if (truncated)
        {
            builder.Append("\n[stopped at max_results=").Append(maxResults).Append("; more matches may exist]");
        }

        if (skipped > 0)
        {
            builder.Append("\n[skipped ").Append(skipped).Append(" file(s) that were binary, larger than 1 MB, unreadable, or symbolic links]");
        }

        var limit = Math.Max(256, context.MaxOutputCharacters);
        var content = builder.ToString();
        var budgetTruncated = false;
        if (content.Length > limit)
        {
            budgetTruncated = true;
            content = string.Concat(content.AsSpan(0, limit), "\n[output truncated to fit the tool output limit]");
        }

        var summary = $"{results.Count} match(es) in {scanned} file(s)" + (truncated || budgetTruncated ? " (truncated)" : string.Empty);
        return ToolResult.Ok(content, summary);
    }
}
