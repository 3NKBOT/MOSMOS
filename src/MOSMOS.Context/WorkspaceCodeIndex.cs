using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MOSMOS.Context;

public sealed record CodeSymbol(
    string Name,
    string Kind,
    string RelativePath,
    int LineNumber,
    string Signature);

public sealed record CodeSearchHit(
    string RelativePath,
    int LineNumber,
    string? SymbolName,
    string? Kind,
    double Score,
    string Snippet);

public sealed record WorkspaceIndexStatistics(int Read, int Reused, int Removed);

public interface IWorkspaceCodeIndex
{
    Task<int> IndexWorkspaceAsync(string workspaceRoot, CancellationToken cancellationToken = default);
    IReadOnlyList<CodeSearchHit> Search(string workspaceRoot, string query, int maxResults = 20);
    string BuildRepositoryMap(string workspaceRoot, int maxCharacters = 4000);
}

/// <summary>
/// Indexes workspace source files and extracts C# symbols and keywords for fast hybrid retrieval.
/// </summary>
public sealed partial class WorkspaceCodeIndex : IWorkspaceCodeIndex
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".vs", "dist", "build", "target", "packages", ".mosmos"
    };

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".fs", ".vb", ".xaml", ".axaml", ".razor", ".cshtml", ".css", ".scss", ".sass", ".less", ".html", ".htm",
        ".vue", ".svelte", ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".py", ".rb", ".go", ".rs", ".java",
        ".kt", ".kts", ".swift", ".php", ".c", ".h", ".cpp", ".cc", ".cxx", ".hpp", ".hh", ".sh", ".bash",
        ".zsh", ".ps1", ".psm1", ".psd1", ".bat", ".cmd", ".sql",
    };

    private static readonly HashSet<string> IndexedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".fsproj", ".vbproj", ".props", ".targets", ".sln", ".slnx",
        ".json", ".jsonc", ".md", ".mdx", ".txt", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf",
        ".editorconfig", ".graphql", ".gql", ".proto",
    };

    static WorkspaceCodeIndex() => IndexedExtensions.UnionWith(CodeExtensions);

    private const long MaxFileSizeBytes = 1024 * 1024;
    private readonly Dictionary<string, List<IndexedFile>> _indexes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private readonly Dictionary<string, WorkspaceIndexStatistics> _statistics = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _assetStamps = new(StringComparer.OrdinalIgnoreCase);

    public WorkspaceIndexStatistics? GetIndexStatistics(string workspaceRoot)
    {
        lock (_lock) return _statistics.GetValueOrDefault(Path.GetFullPath(workspaceRoot));
    }

    public async Task<int> IndexWorkspaceAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return 0;
        }

        var rootFull = Path.GetFullPath(workspaceRoot);
        await _indexGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Dictionary<string, IndexedFile> previous;
            lock (_lock)
            {
                previous = _indexes.TryGetValue(rootFull, out var existing)
                    ? existing.ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
                    : new(StringComparer.OrdinalIgnoreCase);
            }
            var files = new List<IndexedFile>();
            var changed = false;
            var read = 0;
            var reused = 0;

            foreach (var filePath in EnumerateSafeFiles(rootFull))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(filePath);
                    if (info.Length > MaxFileSizeBytes) continue;

                    var relative = Path.GetRelativePath(rootFull, filePath).Replace('\\', '/');
                    if (previous.Remove(relative, out var cached) &&
                        cached.Length == info.Length && cached.ModifiedUtc == info.LastWriteTimeUtc)
                    {
                        files.Add(cached);
                        reused++;
                        continue;
                    }
                    changed = true;
                    var lines = await File.ReadAllLinesAsync(filePath, cancellationToken).ConfigureAwait(false);
                    var extension = Path.GetExtension(filePath);
                    var tree = extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                        ? CSharpSyntaxTree.ParseText(string.Join("\n", lines), path: relative, cancellationToken: cancellationToken)
                        : null;
                    var symbols = tree is not null
                        ? ExtractRoslynSymbols(tree, relative)
                        : CodeExtensions.Contains(extension) ? ExtractGenericSymbols(relative, lines) : [];
                    var tokenCounts = Tokenize(lines);
                    files.Add(new IndexedFile(relative, lines, symbols, tokenCounts, info.Length, info.LastWriteTimeUtc, tree));
                    read++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip unreadable files.
                }
            }

            var assetStamp = string.Join("|", files.Where(f => f.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).Select(f =>
                {
                    var asset = new FileInfo(Path.Combine(rootFull, Path.GetDirectoryName(f.RelativePath) ?? "", "obj", "project.assets.json"));
                    return asset.Exists ? $"{f.RelativePath}:{asset.Length}:{asset.LastWriteTimeUtc.Ticks}" : f.RelativePath;
                }));
            lock (_lock)
            {
                _indexes[rootFull] = files;
                _statistics[rootFull] = new WorkspaceIndexStatistics(read, reused, previous.Count);
                if (changed || previous.Count > 0 || !_assetStamps.TryGetValue(rootFull, out var stamp) || stamp != assetStamp)
                    _analyses.Remove(rootFull);
                _assetStamps[rootFull] = assetStamp;
            }

            return files.Count;
        }
        finally { _indexGate.Release(); }
    }

    public IReadOnlyList<CodeSearchHit> Search(string workspaceRoot, string query, int maxResults = 20)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var rootFull = Path.GetFullPath(workspaceRoot);
        List<IndexedFile>? files;
        lock (_lock)
        {
            if (!_indexes.TryGetValue(rootFull, out files))
            {
                return [];
            }
        }

        var queryTokens = TokenizeQuery(query);
        if (queryTokens.Count == 0)
        {
            return [];
        }

        var normalizedQuery = query.Trim();
        var hits = new List<CodeSearchHit>();

        foreach (var file in files)
        {
            // 1. Symbol matches (highest weight)
            foreach (var symbol in file.Symbols)
            {
                var score = 0.0;
                if (string.Equals(symbol.Name, normalizedQuery, StringComparison.OrdinalIgnoreCase))
                {
                    score += 10.0;
                }

                foreach (var token in queryTokens)
                {
                    if (string.Equals(symbol.Name, token, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 10.0;
                    }
                    else if (symbol.Name.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 5.0;
                    }
                    else if (symbol.Signature.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 2.0;
                    }
                }

                if (score > 0)
                {
                    hits.Add(new CodeSearchHit(file.RelativePath, symbol.LineNumber, symbol.Name, symbol.Kind, score, symbol.Signature));
                }
            }

            // 2. File-level keyword/path match
            var fileScore = 0.0;
            foreach (var token in queryTokens)
            {
                if (file.RelativePath.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    fileScore += 3.0;
                }

                if (file.TokenCounts.TryGetValue(token, out var count))
                {
                    fileScore += Math.Min(count, 5) * 1.0;
                }
            }

            if (normalizedQuery.Length >= 2 &&
                file.Lines.Any(line => line.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase)))
            {
                fileScore += 6.0;
            }

            if (fileScore > 0)
            {
                var firstMatchLine = FindFirstMatchingLine(file.Lines, queryTokens);
                var snippet = firstMatchLine > 0 && firstMatchLine <= file.Lines.Length
                    ? file.Lines[firstMatchLine - 1].Trim()
                    : file.RelativePath;
                hits.Add(new CodeSearchHit(file.RelativePath, Math.Max(1, firstMatchLine), null, "file", fileScore, snippet));
            }
        }

        return hits
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, maxResults))
            .ToList();
    }

    public string BuildRepositoryMap(string workspaceRoot, int maxCharacters = 4000)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || maxCharacters < 100)
        {
            return string.Empty;
        }

        var rootFull = Path.GetFullPath(workspaceRoot);
        List<IndexedFile> files;
        lock (_lock)
        {
            if (!_indexes.TryGetValue(rootFull, out var indexed))
            {
                return string.Empty;
            }

            files = indexed
                .OrderBy(file => Depth(file.RelativePath))
                .ThenBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (files.Count == 0)
        {
            return string.Empty;
        }

        var limit = Math.Min(maxCharacters, 32_000);
        var builder = new StringBuilder();
        builder.Append("Repository map: ").Append(files.Count).Append(" indexed file(s)");
        var projects = files
            .Where(file => IsProjectFile(file.RelativePath))
            .Select(file => file.RelativePath)
            .Take(12)
            .ToList();
        if (projects.Count > 0)
        {
            builder.Append("\nProjects: ").Append(string.Join(", ", projects));
        }

        if (builder.Length > limit)
        {
            return builder.ToString(0, limit);
        }

        var truncated = false;
        string? currentDirectory = null;

        bool TryAppendLine(string line)
        {
            if (builder.Length + 1 + line.Length + 40 > limit)
            {
                return false;
            }

            builder.Append('\n').Append(line);
            return true;
        }

        foreach (var file in files)
        {
            var directory = DirectoryPart(file.RelativePath);
            if (!string.Equals(directory, currentDirectory, StringComparison.Ordinal))
            {
                currentDirectory = directory;
                var header = directory.Length == 0 ? "  ./" : "  " + directory + "/";
                if (!TryAppendLine(header))
                {
                    truncated = true;
                    break;
                }
            }

            var fileName = FileNamePart(file.RelativePath);
            var names = file.Symbols.Select(symbol => symbol.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var shown = names.Take(6).ToList();
            var suffix = names.Count > shown.Count ? $" +{names.Count - shown.Count} more" : string.Empty;
            var entry = shown.Count == 0
                ? $"    {fileName}"
                : $"    {fileName} — {string.Join(", ", shown)}{suffix}";
            if (!TryAppendLine(entry))
            {
                truncated = true;
                break;
            }
        }

        if (truncated)
        {
            builder.Append("\n[repository map truncated]");
        }

        return builder.ToString();
    }

    private static bool IsProjectFile(string relativePath) =>
        relativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
        relativePath.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ||
        relativePath.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) ||
        relativePath.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
        relativePath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);

    private static int Depth(string relativePath)
    {
        var depth = 0;
        foreach (var character in relativePath)
        {
            if (character == '/')
            {
                depth++;
            }
        }

        return depth;
    }

    private static string DirectoryPart(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash < 0 ? string.Empty : relativePath[..slash];
    }

    private static string FileNamePart(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash < 0 ? relativePath : relativePath[(slash + 1)..];
    }

    private static List<CodeSymbol> ExtractGenericSymbols(string relativePath, string[] lines)
    {
        var symbols = new List<CodeSymbol>();
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0 || line.Length > 500)
            {
                continue;
            }

            string? kind = null;
            string? name = null;
            var match = GenericDeclarationRegex().Match(line);
            if (match.Success)
            {
                var keyword = match.Groups["keyword"].Value;
                kind = keyword switch
                {
                    "def" or "func" or "fn" or "function" or "fun" => "function",
                    "object" => "class",
                    _ => keyword,
                };
                name = match.Groups["name"].Value;
            }
            else
            {
                match = ArrowFunctionRegex().Match(line);
                if (match.Success)
                {
                    kind = "function";
                    name = match.Groups["name"].Value;
                }
            }

            if (kind is null || string.IsNullOrEmpty(name))
            {
                continue;
            }

            var signature = line.Trim();
            if (signature.Length > 240)
            {
                signature = signature[..240] + "…";
            }

            symbols.Add(new CodeSymbol(name, kind, relativePath, index + 1, signature));
        }

        return symbols;
    }

    private static IEnumerable<string> EnumerateSafeFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(current);
            }
            catch
            {
                continue;
            }

            foreach (var dir in subDirs)
            {
                var name = Path.GetFileName(dir);
                if (IgnoredDirectories.Contains(name))
                {
                    continue;
                }

                var attrs = File.GetAttributes(dir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                stack.Push(dir);
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                if (IndexedExtensions.Contains(Path.GetExtension(file)))
                {
                    yield return file;
                }
            }
        }
    }

    private static Dictionary<string, int> Tokenize(string[] lines)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            foreach (Match match in TokenRegex().Matches(line))
            {
                var token = match.Value;
                if (token.Length >= 2)
                {
                    counts[token] = counts.TryGetValue(token, out var existing) ? existing + 1 : 1;
                }
            }
        }
        return counts;
    }

    private static List<string> TokenizeQuery(string query) =>
        TokenRegex().Matches(query).Select(m => m.Value).Where(t => t.Length >= 2).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static int FindFirstMatchingLine(string[] lines, List<string> tokens)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var token in tokens)
            {
                if (lines[i].Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return i + 1;
                }
            }
        }
        return 1;
    }

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"^\s*(?:(?:export|default|public|private|protected|internal|static|final|abstract|virtual|override|async|suspend|inline|extern|unsafe|open|data|sealed|partial|readonly|declare|pub(?:\([^)]*\))?)\s+)*(?<keyword>function|func|fn|def|class|interface|trait|struct|enum|record|type|module|object|protocol|extension|fun)\s+(?<name>[A-Za-z_$][A-Za-z0-9_$]*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex GenericDeclarationRegex();

    [GeneratedRegex(@"^\s*(?:export\s+)?(?:default\s+)?(?:const|let|var)\s+(?<name>[A-Za-z_$][A-Za-z0-9_$]*)\s*(?::[^=]+)?=\s*(?:async\s+)?(?:\([^)]*\)|[A-Za-z_$][A-Za-z0-9_$]*)\s*=>", RegexOptions.CultureInvariant)]
    private static partial Regex ArrowFunctionRegex();

    private sealed record IndexedFile(
        string RelativePath,
        string[] Lines,
        List<CodeSymbol> Symbols,
        Dictionary<string, int> TokenCounts,
        long Length,
        DateTime ModifiedUtc,
        SyntaxTree? Tree);
}
