using System.Text.Json;
using MOSMOS.Context;
using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Desktop.Services;

public abstract class CodeIntelligenceTool(IWorkspaceCodeIndex index, ICSharpCodeIntelligence intelligence) : ToolBase
{
    protected abstract string Operation { get; }
    protected abstract string[] Allowed { get; }
    protected ICSharpCodeIntelligence Intelligence => intelligence;

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        if (arguments.EnumerateObject().Any(p => !Allowed.Contains(p.Name, StringComparer.Ordinal)))
            return ToolArgumentValidationResult.Invalid("Unknown argument.");
        foreach (var name in Allowed)
        {
            if (!arguments.TryGetProperty(name, out var value))
            {
                if (name == "path" && Operation == "diagnostics") continue;
                return ToolArgumentValidationResult.Invalid($"Missing '{name}'.");
            }
            if (name == "line")
            {
                if (!value.TryGetInt32(out var line) || line < 1)
                    return ToolArgumentValidationResult.Invalid("line must be a positive integer.");
            }
            else if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()) ||
                     value.GetString()!.Length > 1000)
                return ToolArgumentValidationResult.Invalid($"'{name}' must be a non-empty string of up to 1000 characters.");
        }
        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        await index.IndexWorkspaceAsync(context.WorkspaceRoot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        string Get(string key) => arguments.GetProperty(key).GetString()!;
        string Format(IEnumerable<CodeLocation> locations)
        {
            var text = string.Join("\n", locations.Select(location =>
                $"{location.Path}:{location.Line}-{location.EndLine} {location.Kind} {location.Name}  {location.Signature}"));
            return text.Length == 0 ? "No matching symbols found in the indexed workspace." : text;
        }

        switch (Operation)
        {
            case "definition":
                return ToolResult.Ok(Format(intelligence.FindDefinitions(context.WorkspaceRoot, Get("symbol"))), "Definition lookup completed.");
            case "references":
                return ToolResult.Ok(Format(intelligence.FindReferences(context.WorkspaceRoot, Get("symbol"))), "Reference lookup completed.");
            case "read":
                var symbol = intelligence.ReadSymbol(context.WorkspaceRoot, Get("path"), arguments.GetProperty("line").GetInt32());
                return symbol is null ? ToolResult.Fail("not_found", "No indexed C# declaration contains that line.")
                    : ToolResult.Ok($"{symbol.Location.Path}:{symbol.Location.Line}-{symbol.Location.EndLine}\n{symbol.Text}" +
                        (symbol.Truncated ? "\n[truncated]" : ""), "Symbol read.");
            default:
                var path = arguments.TryGetProperty("path", out var pathValue) ? pathValue.GetString() : null;
                var diagnostics = intelligence.GetDiagnostics(context.WorkspaceRoot, path);
                return ToolResult.Ok(diagnostics.Count == 0
                    ? "No source diagnostics found by the current analysis. Run build_project for authoritative results."
                    : string.Join("\n", diagnostics.Select(d => $"{d.Path}:{d.Line}:{d.Column} {d.Severity} {d.Id}: {d.Message}")),
                    "C# analysis diagnostics collected.");
        }
    }
}

public sealed class FindDefinitionTool(IWorkspaceCodeIndex index, ICSharpCodeIntelligence intelligence) : CodeIntelligenceTool(index, intelligence)
{
    protected override string Operation => "definition";
    protected override string[] Allowed => ["symbol"];
    public override ToolDefinition Definition { get; } = new()
    {
        Name = "find_definition", Description = "Find C# declarations by exact name or Type.Member.",
        ParametersSchemaJson = """{"type":"object","properties":{"symbol":{"type":"string"}},"required":["symbol"],"additionalProperties":false}"""
    };
}

public sealed class FindReferencesTool(IWorkspaceCodeIndex index, ICSharpCodeIntelligence intelligence) : CodeIntelligenceTool(index, intelligence)
{
    protected override string Operation => "references";
    protected override string[] Allowed => ["symbol"];
    public override ToolDefinition Definition { get; } = new()
    {
        Name = "find_references", Description = "Find resolved C# references to an exact symbol name or Type.Member. Overloads may be combined.",
        ParametersSchemaJson = """{"type":"object","properties":{"symbol":{"type":"string"}},"required":["symbol"],"additionalProperties":false}"""
    };
}

public sealed class ReadSymbolTool(IWorkspaceCodeIndex index, ICSharpCodeIntelligence intelligence) : CodeIntelligenceTool(index, intelligence)
{
    protected override string Operation => "read";
    protected override string[] Allowed => ["path", "line"];
    public override ToolDefinition Definition { get; } = new()
    {
        Name = "read_symbol", Description = "Read the smallest C# declaration containing a line in an indexed file.",
        ParametersSchemaJson = """{"type":"object","properties":{"path":{"type":"string"},"line":{"type":"integer","minimum":1}},"required":["path","line"],"additionalProperties":false}"""
    };
}

public sealed class CodeDiagnosticsTool(IWorkspaceCodeIndex index, ICSharpCodeIntelligence intelligence) : CodeIntelligenceTool(index, intelligence)
{
    protected override string Operation => "diagnostics";
    protected override string[] Allowed => ["path"];
    public override ToolDefinition Definition { get; } = new()
    {
        Name = "code_diagnostics", Description = "Get best-effort C# compiler diagnostics, optionally for one file. Build results are authoritative.",
        ParametersSchemaJson = """{"type":"object","properties":{"path":{"type":"string"}},"additionalProperties":false}"""
    };
}

public sealed class GetRepoMapTool(IWorkspaceCodeIndex index) : ToolBase
{
    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        if (arguments.EnumerateObject().Any(property => property.Name != "max_characters"))
            return ToolArgumentValidationResult.Invalid("Unknown argument.");
        if (arguments.TryGetProperty("max_characters", out var value)
            && (!value.TryGetInt32(out var max) || max is < 500 or > 16000))
            return ToolArgumentValidationResult.Invalid("max_characters must be an integer between 500 and 16000.");
        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        await index.IndexWorkspaceAsync(context.WorkspaceRoot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var maxCharacters = arguments.TryGetProperty("max_characters", out var value) ? value.GetInt32() : 4000;
        maxCharacters = Math.Min(maxCharacters, Math.Max(500, context.MaxOutputCharacters));
        var map = index.BuildRepositoryMap(context.WorkspaceRoot, maxCharacters);
        return map.Length == 0
            ? ToolResult.Ok("No indexed files were found in this workspace.", "Repository map is empty.")
            : ToolResult.Ok(map, "Repository map built.");
    }

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "get_repo_map",
        Description = "Show a compact map of indexed workspace files, projects, and key symbols to orient yourself before searching. Read-only.",
        ParametersSchemaJson = """{"type":"object","properties":{"max_characters":{"type":"integer","minimum":500,"maximum":16000}},"additionalProperties":false}"""
    };
}
