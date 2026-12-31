using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MOSMOS.Context;

public sealed record CodeLocation(string Path, int Line, int EndLine, string Name, string Kind, string Signature);
public sealed record CodeDiagnostic(string Path, int Line, int Column, string Id, string Severity, string Message);
public sealed record SymbolText(CodeLocation Location, string Text, bool Truncated);

public interface ICSharpCodeIntelligence
{
    IReadOnlyList<CodeLocation> FindDefinitions(string root, string symbol, int limit = 20);
    IReadOnlyList<CodeLocation> FindReferences(string root, string symbol, int limit = 50);
    SymbolText? ReadSymbol(string root, string path, int line, int maxCharacters = 12000);
    IReadOnlyList<CodeDiagnostic> GetDiagnostics(string root, string? path = null, int limit = 100);
}

public sealed partial class WorkspaceCodeIndex : ICSharpCodeIntelligence
{
    private readonly Dictionary<string, Lazy<AnalysisSnapshot>> _analyses = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, PortableExecutableReference> References = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<IReadOnlyList<MetadataReference>> PlatformReferences = new(() =>
    {
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => path.Contains($"{Path.DirectorySeparatorChar}shared{Path.DirectorySeparatorChar}Microsoft.NETCore.App{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                           path.Contains($"{Path.DirectorySeparatorChar}shared{Path.DirectorySeparatorChar}Microsoft.WindowsDesktop.App{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));
        return paths.Select(Reference).ToArray();
    });

    private static PortableExecutableReference Reference(string path) =>
        References.GetOrAdd(path, static p => MetadataReference.CreateFromFile(p));

    private static IEnumerable<(SyntaxNode Node, string Name, string Kind)> Declarations(SyntaxNode root)
    {
        foreach (var node in root.DescendantNodes())
        {
            var declaration = node switch
            {
                ClassDeclarationSyntax n => (n.Identifier.ValueText, "class"),
                StructDeclarationSyntax n => (n.Identifier.ValueText, "struct"),
                InterfaceDeclarationSyntax n => (n.Identifier.ValueText, "interface"),
                RecordDeclarationSyntax n => (n.Identifier.ValueText, "record"),
                EnumDeclarationSyntax n => (n.Identifier.ValueText, "enum"),
                DelegateDeclarationSyntax n => (n.Identifier.ValueText, "delegate"),
                MethodDeclarationSyntax n => (n.Identifier.ValueText, "method"),
                ConstructorDeclarationSyntax n => (n.Identifier.ValueText, "constructor"),
                PropertyDeclarationSyntax n => (n.Identifier.ValueText, "property"),
                EventDeclarationSyntax n => (n.Identifier.ValueText, "event"),
                VariableDeclaratorSyntax n when n.Parent?.Parent is FieldDeclarationSyntax => (n.Identifier.ValueText, "field"),
                LocalFunctionStatementSyntax n => (n.Identifier.ValueText, "local function"),
                _ => ("", ""),
            };
            if (declaration.Item1.Length > 0) yield return (node, declaration.Item1, declaration.Item2);
        }
    }

    private static List<CodeSymbol> ExtractRoslynSymbols(SyntaxTree tree, string path) =>
        Declarations(tree.GetRoot()).Select(d =>
        {
            var line = tree.GetLineSpan(d.Node.Span).StartLinePosition.Line;
            var signature = d.Node.SyntaxTree.GetText().Lines[line].ToString().Trim();
            return new CodeSymbol(d.Name, d.Kind, path, line + 1, signature);
        }).ToList();

    private AnalysisSnapshot? Analysis(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        var key = Path.GetFullPath(root);
        Lazy<AnalysisSnapshot> analysis;
        lock (_lock)
        {
            if (!_indexes.TryGetValue(key, out var files)) return null;
            if (!_analyses.TryGetValue(key, out analysis!))
            {
                var snapshot = files.ToArray();
                analysis = new Lazy<AnalysisSnapshot>(() => new AnalysisSnapshot(key, snapshot));
                _analyses[key] = analysis;
            }
        }
        return analysis.Value;
    }

    public IReadOnlyList<CodeLocation> FindDefinitions(string root, string symbol, int limit = 20)
    {
        var analysis = Analysis(root);
        if (analysis is null || string.IsNullOrWhiteSpace(symbol)) return [];
        return analysis.Declarations.Where(d => Matches(d, symbol.Trim())).Select(Location)
            .Take(Math.Clamp(limit, 1, 200)).ToArray();
    }

    public IReadOnlyList<CodeLocation> FindReferences(string root, string symbol, int limit = 50)
    {
        var analysis = Analysis(root);
        if (analysis is null || string.IsNullOrWhiteSpace(symbol)) return [];
        var targets = analysis.Declarations.Where(d => Matches(d, symbol.Trim()))
            .Select(d => SymbolId(d.Model.GetDeclaredSymbol(d.Node))).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
        if (targets.Count == 0) return [];
        var results = new List<CodeLocation>();
        var simpleName = symbol.Trim().Split('.').Last();
        foreach (var source in analysis.Sources)
        {
            foreach (var name in source.Tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (name.Identifier.ValueText != simpleName) continue;
                var resolved = source.Model.GetSymbolInfo(name).Symbol;
                if (resolved is IAliasSymbol alias) resolved = alias.Target;
                if (!targets.Contains(SymbolId(resolved))) continue;
                var line = source.Tree.GetLineSpan(name.Span).StartLinePosition.Line + 1;
                var signature = source.Tree.GetText().Lines[line - 1].ToString().Trim();
                results.Add(new CodeLocation(source.Tree.FilePath, line, line, name.Identifier.ValueText, "reference", signature));
                if (results.Count >= Math.Clamp(limit, 1, 200)) return results;
            }
        }
        return results;
    }

    public SymbolText? ReadSymbol(string root, string path, int line, int maxCharacters = 12000)
    {
        var analysis = Analysis(root);
        if (analysis is null || line < 1) return null;
        var normalized = path.Replace('\\', '/').TrimStart('.', '/');
        var declaration = analysis.Declarations.Where(d =>
            string.Equals(d.Tree.FilePath, normalized, StringComparison.OrdinalIgnoreCase) &&
            d.Tree.GetLineSpan(d.Node.Span).StartLinePosition.Line <= line - 1 &&
            d.Tree.GetLineSpan(d.Node.Span).EndLinePosition.Line >= line - 1)
            .OrderBy(d => d.Node.Span.Length).FirstOrDefault();
        if (declaration is null) return null;
        var text = declaration.Node.ToFullString().Trim();
        var limit = Math.Clamp(maxCharacters, 100, 24000);
        return new SymbolText(Location(declaration), text.Length > limit ? text[..limit] : text, text.Length > limit);
    }

    public IReadOnlyList<CodeDiagnostic> GetDiagnostics(string root, string? path = null, int limit = 100)
    {
        var analysis = Analysis(root);
        if (analysis is null) return [];
        var normalized = path?.Replace('\\', '/').TrimStart('.', '/');
        var diagnostics = normalized is null
            ? analysis.Compilations.SelectMany(c => c.GetDiagnostics())
            : analysis.Sources.Where(s => string.Equals(s.Tree.FilePath, normalized, StringComparison.OrdinalIgnoreCase))
                .SelectMany(s => s.Model.GetDiagnostics());
        return diagnostics
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning &&
                d.Location.IsInSource && (normalized is null || string.Equals(d.Location.SourceTree?.FilePath, normalized, StringComparison.OrdinalIgnoreCase)))
            .Select(d =>
            {
                var span = d.Location.GetLineSpan();
                return new CodeDiagnostic(span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
                    d.Id, d.Severity.ToString(), d.GetMessage());
            }).Distinct().Take(Math.Clamp(limit, 1, 200)).ToArray();
    }

    private static string? SymbolId(ISymbol? symbol)
    {
        if (symbol is IMethodSymbol { MethodKind: MethodKind.ReducedExtension } method)
            symbol = method.ReducedFrom;
        symbol = symbol?.OriginalDefinition;
        var id = symbol?.GetDocumentationCommentId();
        if (id is not null) return $"{symbol!.ContainingAssembly?.Identity.Name}:{id}";
        var location = symbol?.Locations.FirstOrDefault(location => location.IsInSource);
        return location is null ? null : $"{location.SourceTree?.FilePath}:{location.SourceSpan.Start}";
    }

    private static bool Matches(Declaration declaration, string query)
    {
        if (string.Equals(declaration.Name, query, StringComparison.Ordinal)) return true;
        if (!query.Contains('.')) return false;
        var containing = declaration.Model.GetDeclaredSymbol(declaration.Node)?.ContainingType?.Name;
        return containing is not null && string.Equals($"{containing}.{declaration.Name}", query, StringComparison.Ordinal);
    }

    private static CodeLocation Location(Declaration declaration)
    {
        var span = declaration.Tree.GetLineSpan(declaration.Node.Span);
        var line = span.StartLinePosition.Line + 1;
        return new CodeLocation(span.Path, line, span.EndLinePosition.Line + 1, declaration.Name, declaration.Kind,
            declaration.Tree.GetText().Lines[line - 1].ToString().Trim());
    }

    private sealed record Declaration(SyntaxNode Node, string Name, string Kind, SyntaxTree Tree, SemanticModel Model);
    private sealed record Source(SyntaxTree Tree, SemanticModel Model);

    private sealed class AnalysisSnapshot
    {
        public List<CSharpCompilation> Compilations { get; } = [];
        public List<Source> Sources { get; } = [];
        public List<Declaration> Declarations { get; } = [];

        public AnalysisSnapshot(string root, IndexedFile[] files)
        {
            var projects = files.Where(f => f.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
            string Owner(string path) => projects.Keys
                .Where(p => string.IsNullOrEmpty(Path.GetDirectoryName(p)) ||
                    path.StartsWith(Path.GetDirectoryName(p)!.Replace('\\', '/') + "/", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => Path.GetDirectoryName(p)?.Length ?? 0).FirstOrDefault() ?? "";
            var groups = files.Where(f => f.Tree is not null).GroupBy(f => Owner(f.RelativePath), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
            var built = new Dictionary<string, CSharpCompilation>(StringComparer.OrdinalIgnoreCase);
            var building = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            CSharpCompilation? Build(string key)
            {
                if (built.TryGetValue(key, out var existing)) return existing;
                if (!building.Add(key)) return null;
                var refs = PlatformReferences.Value.ToList();
                var trees = groups.TryGetValue(key, out var sources) ? sources.Select(f => f.Tree!).ToList() : [];
                if (projects.TryGetValue(key, out var project))
                {
                    try
                    {
                        var xml = XDocument.Parse(string.Join("\n", project.Lines));
                        var projectDir = Path.GetDirectoryName(Path.Combine(root, key))!;
                        foreach (var reference in xml.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
                        {
                            var include = (string?)reference.Attribute("Include");
                            if (string.IsNullOrWhiteSpace(include)) continue;
                            var full = Path.GetFullPath(Path.Combine(projectDir, include.Replace('\\', Path.DirectorySeparatorChar)));
                            var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
                            if (projects.ContainsKey(relative) && Build(relative) is { } dependency) refs.Add(dependency.ToMetadataReference());
                        }
                        if (xml.Descendants().Any(e => e.Name.LocalName == "ImplicitUsings" &&
                            e.Value.Equals("enable", StringComparison.OrdinalIgnoreCase)))
                            trees.Add(CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;", path: ""));
                        AddPackageReferences(projectDir, refs);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or JsonException or ArgumentException)
                    {
                        // Best-effort project-graph discovery: an unreadable or malformed project is skipped while other projects still index.
                    }
                }
                var name = string.IsNullOrEmpty(key) ? "Workspace" : Path.GetFileNameWithoutExtension(key);
                var compilation = CSharpCompilation.Create(name, trees, refs,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
                built[key] = compilation;
                building.Remove(key);
                return compilation;
            }

            foreach (var key in groups.Keys) Build(key);
            foreach (var (key, compilation) in built)
            {
                Compilations.Add(compilation);
                if (!groups.TryGetValue(key, out var sources)) continue;
                foreach (var file in sources)
                {
                    var tree = file.Tree!;
                    var model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
                    Sources.Add(new Source(tree, model));
                    Declarations.AddRange(WorkspaceCodeIndex.Declarations(tree.GetRoot())
                        .Select(d => new Declaration(d.Node, d.Name, d.Kind, tree, model)));
                }
            }
        }

        private static void AddPackageReferences(string projectDir, List<MetadataReference> refs)
        {
            var assetsPath = Path.Combine(projectDir, "obj", "project.assets.json");
            if (!File.Exists(assetsPath)) return;
            using var assets = JsonDocument.Parse(File.ReadAllText(assetsPath));
            var root = assets.RootElement;
            if (!root.TryGetProperty("targets", out var targets) || !root.TryGetProperty("libraries", out var libraries) ||
                !root.TryGetProperty("packageFolders", out var folders)) return;
            var target = targets.EnumerateObject().FirstOrDefault(t => !t.Name.Contains('/'));
            if (target.Value.ValueKind != JsonValueKind.Object) return;
            var existing = refs.Select(r => Path.GetFileName(r.Display)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var package in target.Value.EnumerateObject())
            {
                if (!libraries.TryGetProperty(package.Name, out var library) ||
                    !library.TryGetProperty("type", out var type) || type.GetString() != "package" ||
                    !library.TryGetProperty("path", out var packagePath) || !package.Value.TryGetProperty("compile", out var compile)) continue;
                foreach (var asset in compile.EnumerateObject())
                {
                    if (!asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var folder in folders.EnumerateObject())
                    {
                        var file = Path.Combine(folder.Name, packagePath.GetString()!, asset.Name.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(file)) continue;
                        if (existing.Add(Path.GetFileName(file))) refs.Add(Reference(file));
                        break;
                    }
                }
            }
        }
    }
}
