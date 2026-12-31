using MOSMOS.Context;

namespace MOSMOS.Tests.Context;

public sealed class CSharpCodeIntelligenceTests
{
    [Fact]
    public async Task IncrementalIndexReusesChangedAndRemovesFiles()
    {
        using var temp = new TempDirectory();
        var a = Path.Combine(temp.Path, "A.cs");
        var b = Path.Combine(temp.Path, "B.cs");
        await File.WriteAllTextAsync(a, "public class A { }");
        await File.WriteAllTextAsync(b, "public class B { }");
        var index = new WorkspaceCodeIndex();
        await index.IndexWorkspaceAsync(temp.Path);
        Assert.Equal(new WorkspaceIndexStatistics(2, 0, 0), index.GetIndexStatistics(temp.Path));
        await index.IndexWorkspaceAsync(temp.Path);
        Assert.Equal(new WorkspaceIndexStatistics(0, 2, 0), index.GetIndexStatistics(temp.Path));
        await File.WriteAllTextAsync(a, "public class UpdatedA { public void Run() { } }");
        File.Delete(b);
        await index.IndexWorkspaceAsync(temp.Path);
        Assert.Equal(new WorkspaceIndexStatistics(1, 0, 1), index.GetIndexStatistics(temp.Path));
        Assert.Empty(index.FindDefinitions(temp.Path, "B"));
        Assert.Single(index.FindDefinitions(temp.Path, "UpdatedA.Run"));
    }

    [Fact]
    public async Task ResolvesReferencesAcrossProjectsAndReadsOnlyTheMethod()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "Lib"));
        Directory.CreateDirectory(Path.Combine(temp.Path, "App"));
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "Lib", "Lib.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "App", "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "Lib", "Calculator.cs"), """
            namespace Library;
            public class Calculator
            {
                public int Add(int a, int b)
                {
                    return a + b;
                }
            }
            public class Other { public int Add(int a, int b) => a - b; }
            """);
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "App", "Program.cs"), """
            using Library;
            public class Consumer
            {
                public int Run() => new Calculator().Add(1, 2);
                public int OtherRun() => new Other().Add(1, 2);
            }
            """);
        var index = new WorkspaceCodeIndex();
        await index.IndexWorkspaceAsync(temp.Path);
        var definition = Assert.Single(index.FindDefinitions(temp.Path, "Calculator.Add"));
        Assert.Equal("Lib/Calculator.cs", definition.Path);
        var reference = Assert.Single(index.FindReferences(temp.Path, "Calculator.Add"));
        Assert.Equal("App/Program.cs", reference.Path);
        var method = Assert.IsType<SymbolText>(index.ReadSymbol(temp.Path, definition.Path, 6));
        Assert.Contains("return a + b;", method.Text);
        Assert.DoesNotContain("class Other", method.Text);
        Assert.DoesNotContain(index.GetDiagnostics(temp.Path), d => d.Severity == "Error");
    }

    [Fact]
    public async Task DiagnosticsRefreshAfterEditing()
    {
        using var temp = new TempDirectory();
        var file = Path.Combine(temp.Path, "Demo.cs");
        await File.WriteAllTextAsync(file, "public class Demo { public int Value => missing; }");
        var index = new WorkspaceCodeIndex();
        await index.IndexWorkspaceAsync(temp.Path);
        Assert.Contains(index.GetDiagnostics(temp.Path, "Demo.cs"), d => d.Id == "CS0103" && d.Line == 1);
        await File.WriteAllTextAsync(file, "public class Demo { public int Value => 42; }");
        await index.IndexWorkspaceAsync(temp.Path);
        Assert.DoesNotContain(index.GetDiagnostics(temp.Path, "Demo.cs"), d => d.Severity == "Error");
    }
}
