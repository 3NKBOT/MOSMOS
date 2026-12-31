using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Tools;

public sealed class WorkspaceToolTests : IDisposable
{
    private readonly TempDirectory _workspace = new();

    public WorkspaceToolTests()
    {
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "src"));
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "docs"));
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "node_modules", "pkg"));
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "bin"));

        File.WriteAllText(Path.Combine(_workspace.Path, "README.md"), "# Demo\nHello MOSMOS\nthird line\n");
        File.WriteAllText(
            Path.Combine(_workspace.Path, "src", "App.cs"),
            "class App { static void Main() { Console.WriteLine(\"Hello MOSMOS\"); } }\nclass Helper {}\n");
        File.WriteAllText(Path.Combine(_workspace.Path, "docs", "Guide.md"), "Guide line\n");
        File.WriteAllText(Path.Combine(_workspace.Path, "node_modules", "pkg", "index.js"), "ignored needle\n");
        File.WriteAllText(Path.Combine(_workspace.Path, "bin", "output.dll"), "ignored build output\n");
        File.WriteAllBytes(Path.Combine(_workspace.Path, "binary.dat"), [0x41, 0x00, 0x42, 0x00]);
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void WorkspacePathResolver_RejectsTraversalAndDangerousSegments()
    {
        var resolver = new WorkspacePathResolver(_workspace.Path);

        Assert.EndsWith("inside.txt", resolver.Resolve("sub/../inside.txt"), StringComparison.OrdinalIgnoreCase);
        Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve("../outside.txt"));
        Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve("..\\outside.txt"));
        Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve(Path.GetTempPath()));
        Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve("CON"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<WorkspaceAccessException>(() => resolver.Resolve("README.md:secret"));
        }
    }

    [Fact]
    public async Task ListFiles_NonRecursive_ShowsTopLevelAndSkipsIgnoredFoldersByDefault()
    {
        var result = await DispatchAsync("list_files", "{}");

        Assert.True(result.Success, result.Content);
        Assert.Contains("README.md", result.Content, StringComparison.Ordinal);
        Assert.Contains("src/", result.Content, StringComparison.Ordinal);
        Assert.Contains("docs/", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("node_modules", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("bin/", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("App.cs", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListFiles_RecursiveWithDepthAndIgnoreOptions_ReturnsRealEntries()
    {
        var recursive = await DispatchAsync("list_files", """{"recursive":true,"max_depth":3}""");
        var withIgnored = await DispatchAsync("list_files", """{"recursive":false,"include_ignored":true}""");

        Assert.True(recursive.Success, recursive.Content);
        Assert.Contains("src/App.cs", recursive.Content, StringComparison.Ordinal);
        Assert.Contains("docs/Guide.md", recursive.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("node_modules", recursive.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("output.dll", recursive.Content, StringComparison.Ordinal);

        Assert.True(withIgnored.Success, withIgnored.Content);
        Assert.Contains("node_modules/", withIgnored.Content, StringComparison.Ordinal);
        Assert.Contains("bin/", withIgnored.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListFiles_RespectsMaxEntriesAndReportsTruncation()
    {
        var result = await DispatchAsync("list_files", """{"recursive":true,"max_entries":2}""");

        Assert.True(result.Success, result.Content);
        Assert.Contains("truncated", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadFile_ReturnsNumberedRangeAndContinuationHint()
    {
        var result = await DispatchAsync("read_file", """{"path":"README.md","start_line":2,"max_lines":1}""");

        Assert.True(result.Success, result.Content);
        Assert.Contains("2| Hello MOSMOS", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("1| # Demo", result.Content, StringComparison.Ordinal);
        Assert.Contains("start_line=3", result.Content, StringComparison.Ordinal);
        Assert.Equal("1 line(s) from README.md", result.Summary);
    }

    [Fact]
    public async Task ReadFile_RejectsBinaryFileAndNonFiles()
    {
        var binary = await DispatchAsync("read_file", """{"path":"binary.dat"}""");
        var directory = await DispatchAsync("read_file", """{"path":"src"}""");
        var missing = await DispatchAsync("read_file", """{"path":"missing.txt"}""");
        var beyondEnd = await DispatchAsync("read_file", """{"path":"README.md","start_line":99}""");

        Assert.False(binary.Success);
        Assert.Equal("binary_file", binary.ErrorCode);
        Assert.False(directory.Success);
        Assert.Equal("not_a_file", directory.ErrorCode);
        Assert.False(missing.Success);
        Assert.Equal("not_found", missing.ErrorCode);
        Assert.False(beyondEnd.Success);
        Assert.Equal("line_out_of_range", beyondEnd.ErrorCode);
    }

    [Fact]
    public async Task SearchFiles_FindsMatchesAcrossFilesWithGlobAndCaseOptions()
    {
        var all = await DispatchAsync("search_files", """{"query":"Hello MOSMOS"}""");
        var csharpOnly = await DispatchAsync("search_files", """{"query":"Hello MOSMOS","file_pattern":"*.cs"}""");
        var caseSensitiveMiss = await DispatchAsync("search_files", """{"query":"hello mosmos","case_sensitive":true}""");
        var ignored = await DispatchAsync("search_files", """{"query":"ignored needle","include_ignored":true}""");

        Assert.True(all.Success, all.Content);
        Assert.Contains("README.md:2: Hello MOSMOS", all.Content, StringComparison.Ordinal);
        Assert.Contains("src/App.cs:1:", all.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("node_modules", all.Content, StringComparison.Ordinal);

        Assert.True(csharpOnly.Success, csharpOnly.Content);
        Assert.Contains("src/App.cs:1:", csharpOnly.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("README.md", csharpOnly.Content, StringComparison.Ordinal);

        Assert.True(caseSensitiveMiss.Success, caseSensitiveMiss.Content);
        Assert.Contains("No matches found.", caseSensitiveMiss.Content, StringComparison.Ordinal);

        Assert.True(ignored.Success, ignored.Content);
        Assert.Contains("node_modules/pkg/index.js:1: ignored needle", ignored.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("binary.dat", ignored.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchFiles_RejectsInvalidPatternAndMissingPath()
    {
        var badPattern = await DispatchAsync("search_files", """{"query":"x","file_pattern":"../*.cs"}""");
        var missingPath = await DispatchAsync("search_files", """{"query":"x","path":"missing"}""");

        Assert.False(badPattern.Success);
        Assert.Equal("invalid_arguments", badPattern.ErrorCode);
        Assert.False(missingPath.Success);
        Assert.Equal("not_found", missingPath.ErrorCode);
    }

    [Fact]
    public async Task SearchFiles_SupportsRegexAndRejectsInvalidRegex()
    {
        var regex = await DispatchAsync("search_files", """{"query":"H(ello|i)\\s+MOSMOS","use_regex":true}""");
        var invalid = await DispatchAsync("search_files", """{"query":"[unclosed","use_regex":true}""");

        Assert.True(regex.Success, regex.Content);
        Assert.Contains("README.md:2: Hello MOSMOS", regex.Content, StringComparison.Ordinal);
        Assert.Contains("src/App.cs:1:", regex.Content, StringComparison.Ordinal);
        Assert.False(invalid.Success);
        Assert.Equal("invalid_arguments", invalid.ErrorCode);
    }

    [Fact]
    public async Task GetFileInfo_DescribesFileAndDirectory()
    {
        var file = await DispatchAsync("get_file_info", """{"path":"README.md"}""");
        var directory = await DispatchAsync("get_file_info", """{"path":"src"}""");

        Assert.True(file.Success, file.Content);
        Assert.Contains("type: file", file.Content, StringComparison.Ordinal);
        Assert.Contains("size_bytes:", file.Content, StringComparison.Ordinal);
        Assert.Contains("line_count: 3", file.Content, StringComparison.Ordinal);
        Assert.Contains("path: README.md", file.Content, StringComparison.Ordinal);

        Assert.True(directory.Success, directory.Content);
        Assert.Contains("type: directory", directory.Content, StringComparison.Ordinal);
        Assert.Contains("path: src", directory.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetProjectStructure_ReturnsIndentedTreeAndSkipsBuildFoldersByDefault()
    {
        var tree = await DispatchAsync("get_project_structure", """{"max_depth":3}""");
        var withIgnored = await DispatchAsync("get_project_structure", """{"max_depth":2,"include_ignored":true}""");

        Assert.True(tree.Success, tree.Content);
        Assert.Contains("src/", tree.Content, StringComparison.Ordinal);
        Assert.Contains("App.cs", tree.Content, StringComparison.Ordinal);
        Assert.Contains("README.md", tree.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("node_modules", tree.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("bin/", tree.Content, StringComparison.Ordinal);

        Assert.True(withIgnored.Success, withIgnored.Content);
        Assert.Contains("node_modules/", withIgnored.Content, StringComparison.Ordinal);
        Assert.Contains("pkg/", withIgnored.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetProjectStructure_OnFile_ReturnsNotADirectory()
    {
        var result = await DispatchAsync("get_project_structure", """{"path":"README.md"}""");

        Assert.False(result.Success);
        Assert.Equal("not_a_directory", result.ErrorCode);
    }

    [Theory]
    [InlineData("read_file")]
    [InlineData("list_files")]
    [InlineData("search_files")]
    [InlineData("get_file_info")]
    [InlineData("get_project_structure")]
    public async Task AllTools_DenyAbsolutePathOutsideWorkspace(string toolName)
    {
        using var outside = new TempDirectory();
        File.WriteAllText(Path.Combine(outside.Path, "secret.txt"), "TOP SECRET VALUE");
        var outsideFile = Path.Combine(outside.Path, "secret.txt");
        var arguments = toolName == "search_files"
            ? $$"""{"query":"TOP SECRET","path":{{System.Text.Json.JsonSerializer.Serialize(outside.Path)}}}"""
            : $$"""{"path":{{System.Text.Json.JsonSerializer.Serialize(outsideFile)}}}""";

        var result = await DispatchAsync(toolName, arguments);

        Assert.False(result.Success);
        Assert.Equal("access_denied", result.ErrorCode);
        Assert.DoesNotContain("TOP SECRET VALUE", result.Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("read_file")]
    [InlineData("list_files")]
    [InlineData("search_files")]
    [InlineData("get_file_info")]
    [InlineData("get_project_structure")]
    public async Task AllTools_DenyParentTraversal(string toolName)
    {
        const string relativeEscape = "../outside";
        var arguments = toolName == "search_files"
            ? $$"""{"query":"x","path":"{{relativeEscape}}"}"""
            : $$"""{"path":"{{relativeEscape}}"}""";

        var result = await DispatchAsync(toolName, arguments);

        Assert.False(result.Success);
        Assert.Equal("access_denied", result.ErrorCode);
    }

    [Fact]
    public async Task ReadFile_DeniesSiblingDirectoryWithMatchingPrefix()
    {
        var sibling = _workspace.Path + "-sibling";
        Directory.CreateDirectory(sibling);
        try
        {
            var secret = Path.Combine(sibling, "secret.txt");
            await File.WriteAllTextAsync(secret, "SIBLING SECRET");

            var result = await DispatchAsync("read_file", $$"""{"path":{{System.Text.Json.JsonSerializer.Serialize(secret)}}}""");

            Assert.False(result.Success);
            Assert.Equal("access_denied", result.ErrorCode);
            Assert.DoesNotContain("SIBLING SECRET", result.Content, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(sibling, recursive: true);
        }
    }

    [Fact]
    public async Task DispatchAsync_RejectsMissingDirectoryAsWorkspace()
    {
        var registry = ToolFrameworkTests.CreateRegistry();
        using var temp = new TempDirectory();
        var missing = Path.Combine(temp.Path, "does-not-exist");
        var call = new ToolCall("call-1", "list_files", "{}");

        var result = await registry.DispatchAsync(
            call,
            new ToolExecutionContext { WorkspaceRoot = missing });

        Assert.False(result.Success);
        Assert.Equal("access_denied", result.ErrorCode);
        Assert.Contains("workspace", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ToolResult> DispatchAsync(string toolName, string argumentsJson)
    {
        var registry = ToolFrameworkTests.CreateRegistry();
        var call = new ToolCall("call-1", toolName, argumentsJson);
        return await registry.DispatchAsync(call, new ToolExecutionContext { WorkspaceRoot = _workspace.Path });
    }
}
