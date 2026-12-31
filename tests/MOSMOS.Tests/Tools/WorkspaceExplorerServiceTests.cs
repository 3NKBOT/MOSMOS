using MOSMOS.Tools;

namespace MOSMOS.Tests.Tools;

public sealed class WorkspaceExplorerServiceTests
{
    private readonly WorkspaceExplorerService _service = new();

    [Fact]
    public async Task ListDirectory_ReturnsDirectoriesFirstAndHidesIgnoredFolders()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, "src"));
        Directory.CreateDirectory(Path.Combine(workspace.Path, ".git"));
        Directory.CreateDirectory(Path.Combine(workspace.Path, "node_modules"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "zeta.txt"), "zzz");
        var alpha = Path.Combine(workspace.Path, "alpha.txt");
        await File.WriteAllTextAsync(alpha, "alpha");

        var result = await _service.ListDirectoryAsync(workspace.Path);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(".", result.Directory);
        Assert.Equal(["src", "alpha.txt", "zeta.txt"], result.Entries.Select(entry => entry.Name));
        Assert.True(result.Entries[0].IsDirectory);
        Assert.Equal("src", result.Entries[0].RelativePath);
        Assert.False(result.Entries[1].IsDirectory);
        Assert.Equal(5, result.Entries[1].SizeBytes);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task ListDirectory_Subdirectory_ReportsRelativeDirectoryAndPaths()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, "src", "nested"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "src", "nested", "file.cs"), "class C {}");

        var result = await _service.ListDirectoryAsync(workspace.Path, "src");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("src", result.Directory);
        var nested = Assert.Single(result.Entries);
        Assert.True(nested.IsDirectory);
        Assert.Equal("src/nested", nested.RelativePath);

        var inner = await _service.ListDirectoryAsync(workspace.Path, "src/nested");
        Assert.True(inner.Success, inner.ErrorMessage);
        var file = Assert.Single(inner.Entries);
        Assert.Equal("src/nested/file.cs", file.RelativePath);
        Assert.Equal(10, file.SizeBytes);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("src/../../outside")]
    public async Task ListDirectory_RejectsTraversal(string path)
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, "src"));

        var result = await _service.ListDirectoryAsync(workspace.Path, path);

        Assert.False(result.Success);
        Assert.Equal("access_denied", result.ErrorCode);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public async Task ListDirectory_MissingDirectory_ReturnsNotFound()
    {
        using var workspace = new TempDirectory();

        var result = await _service.ListDirectoryAsync(workspace.Path, "missing");

        Assert.False(result.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    [Fact]
    public async Task ListDirectory_TruncatesAtEntryCap()
    {
        using var workspace = new TempDirectory();
        for (var index = 0; index < WorkspaceExplorerService.MaximumDirectoryEntries + 5; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.Path, $"file-{index:0000}.txt"), "x");
        }

        var result = await _service.ListDirectoryAsync(workspace.Path);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(WorkspaceExplorerService.MaximumDirectoryEntries, result.Entries.Count);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task Search_Literal_IsCaseInsensitiveAndReportsOneBasedLineAndColumn()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, "src"));
        await File.WriteAllTextAsync(
            Path.Combine(workspace.Path, "src", "Sample.cs"),
            "class Sample\n{\n    var greeting = \"HELLO world\";\n    Console.WriteLine(\"hello again\");\n}\n");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "no match here");

        var result = await _service.SearchAsync(workspace.Path, new WorkspaceSearchRequest("hello"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, result.Matches.Count);
        Assert.All(result.Matches, match => Assert.Equal("src/Sample.cs", match.RelativePath));
        Assert.Equal(3, result.Matches[0].Line);
        Assert.Equal(21, result.Matches[0].Column);
        Assert.Equal("var greeting = \"HELLO world\";", result.Matches[0].Text);
        Assert.Equal(4, result.Matches[1].Line);
        Assert.Equal(24, result.Matches[1].Column);
        Assert.Equal(2, result.ScannedFiles);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task Search_RespectsCaseSensitivityFilePatternAndRegex()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "a.cs"), "Alpha beta\nalpha Gamma\n");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "b.txt"), "Alpha beta\nalpha Gamma\n");

        var caseSensitive = await _service.SearchAsync(
            workspace.Path,
            new WorkspaceSearchRequest("Alpha", CaseSensitive: true, FilePattern: "*.cs"));
        var regex = await _service.SearchAsync(
            workspace.Path,
            new WorkspaceSearchRequest(@"alpha\s+G\w+", UseRegex: true, FilePattern: "*.txt"));

        var sensitiveMatch = Assert.Single(caseSensitive.Matches);
        Assert.Equal("a.cs", sensitiveMatch.RelativePath);
        Assert.Equal(1, sensitiveMatch.Line);
        var regexMatch = Assert.Single(regex.Matches);
        Assert.Equal("b.txt", regexMatch.RelativePath);
        Assert.Equal(2, regexMatch.Line);
        Assert.Equal(1, regexMatch.Column);
    }

    [Fact]
    public async Task Search_SkipsIgnoredFoldersBinaryAndOversizedFiles()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, ".git"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, ".git", "config"), "needle inside git\n");
        await File.WriteAllBytesAsync(Path.Combine(workspace.Path, "binary.bin"), [0, 1, 2, (byte)'n', (byte)'e', (byte)'e', (byte)'d', (byte)'l', (byte)'e']);
        var largeBuilder = new System.Text.StringBuilder(1_048_620);
        largeBuilder.Append("needle\n");
        largeBuilder.Append('x', 1_048_600);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "large.txt"), largeBuilder.ToString());

        var defaultResult = await _service.SearchAsync(workspace.Path, new WorkspaceSearchRequest("needle"));
        var includedResult = await _service.SearchAsync(
            workspace.Path,
            new WorkspaceSearchRequest("needle", IncludeIgnored: true));

        Assert.True(defaultResult.Success, defaultResult.ErrorMessage);
        Assert.Empty(defaultResult.Matches);
        Assert.Equal(0, defaultResult.ScannedFiles);
        Assert.True(defaultResult.SkippedFiles >= 2);
        var gitMatch = Assert.Single(includedResult.Matches);
        Assert.Equal(".git/config", gitMatch.RelativePath);
    }

    [Fact]
    public async Task Search_TruncatesAtMaxResults()
    {
        using var workspace = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "lines.txt"), "hit\nhit\nhit\nhit\n");

        var result = await _service.SearchAsync(workspace.Path, new WorkspaceSearchRequest("hit", MaxResults: 2));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, result.Matches.Count);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task Search_RejectsInvalidArgumentsAndTraversal()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, "src"));

        var empty = await _service.SearchAsync(workspace.Path, new WorkspaceSearchRequest(""));
        var badPattern = await _service.SearchAsync(workspace.Path, new WorkspaceSearchRequest("x", FilePattern: "src/*.cs"));
        var badRegex = await _service.SearchAsync(workspace.Path, new WorkspaceSearchRequest("(", UseRegex: true));
        var traversal = await _service.SearchAsync(workspace.Path, new WorkspaceSearchRequest("x", Path: "../outside"));

        Assert.Equal("invalid_arguments", empty.ErrorCode);
        Assert.Equal("invalid_arguments", badPattern.ErrorCode);
        Assert.Equal("invalid_arguments", badRegex.ErrorCode);
        Assert.Equal("access_denied", traversal.ErrorCode);
    }
}
