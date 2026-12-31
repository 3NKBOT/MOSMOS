using MOSMOS.Context;
using MOSMOS.Tests.Tools;

namespace MOSMOS.Tests.Context;

public sealed class WorkspaceCodeIndexTests
{
    [Fact]
    public async Task IndexWorkspaceAsync_ExtractsCSharpSymbolsAndRanksMatches()
    {
        using var dir = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "Calculator.cs"), """
            namespace Demo;
            public class Calculator
            {
                public int Multiply(int a, int b) => a * b;
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "Notes.md"), "General project notes.");

        var index = new WorkspaceCodeIndex();
        var count = await index.IndexWorkspaceAsync(dir.Path);

        Assert.Equal(2, count);
        var hits = index.Search(dir.Path, "Multiply");
        Assert.NotEmpty(hits);
        Assert.Equal("Calculator.cs", hits[0].RelativePath);
        Assert.Equal("Multiply", hits[0].SymbolName);
    }

    [Fact]
    public async Task IndexWorkspaceAsync_IndexesExpandedFileTypesAndGenericSymbols()
    {
        using var dir = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(dir.Path, "web"));
        Directory.CreateDirectory(Path.Combine(dir.Path, "scripts"));
        Directory.CreateDirectory(Path.Combine(dir.Path, "config"));
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "web", "app.ts"), """
            export async function loadItems() { return []; }
            export class Store {}
            const buildRow = (x: number) => x;
            """);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "scripts", "tool.py"), """
            class Runner:
                def main(self):
                    pass
            """);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "config", "settings.yaml"), "featureFlag: enabled\n");

        var index = new WorkspaceCodeIndex();
        var count = await index.IndexWorkspaceAsync(dir.Path);

        Assert.Equal(3, count);
        var functionHit = index.Search(dir.Path, "loadItems")[0];
        Assert.Equal("web/app.ts", functionHit.RelativePath);
        Assert.Equal("loadItems", functionHit.SymbolName);
        Assert.Equal("function", functionHit.Kind);
        var classHit = index.Search(dir.Path, "Runner")[0];
        Assert.Equal("scripts/tool.py", classHit.RelativePath);
        Assert.Equal("Runner", classHit.SymbolName);
        var configHit = index.Search(dir.Path, "featureFlag").First(hit => hit.RelativePath == "config/settings.yaml");
        Assert.Equal("file", configHit.Kind);
    }

    [Fact]
    public async Task BuildRepositoryMap_ListsProjectsFilesSymbolsAndHonorsCharacterBudget()
    {
        using var dir = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(dir.Path, "src"));
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "src", "Calculator.cs"), """
            namespace Demo;
            public class Calculator
            {
                public int Multiply(int a, int b) => a * b;
            }
            """);

        var index = new WorkspaceCodeIndex();
        Assert.Equal(string.Empty, index.BuildRepositoryMap(dir.Path));
        await index.IndexWorkspaceAsync(dir.Path);

        var map = index.BuildRepositoryMap(dir.Path);
        Assert.Contains("Repository map:", map, StringComparison.Ordinal);
        Assert.Contains("Demo.csproj", map, StringComparison.Ordinal);
        Assert.Contains("src/", map, StringComparison.Ordinal);
        Assert.Contains("Calculator.cs", map, StringComparison.Ordinal);
        Assert.Contains("Calculator", map, StringComparison.Ordinal);

        var bounded = index.BuildRepositoryMap(dir.Path, 150);
        Assert.True(bounded.Length <= 150, $"Map length {bounded.Length} exceeded the budget.");
        Assert.Contains("[repository map truncated]", bounded, StringComparison.Ordinal);
    }
}
