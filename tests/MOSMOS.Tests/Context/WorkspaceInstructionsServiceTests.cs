using MOSMOS.Context;
using MOSMOS.Tests.Tools;

namespace MOSMOS.Tests.Context;

public sealed class WorkspaceInstructionsServiceTests
{
    [Fact]
    public async Task LoadAsync_PrefersAgentsMdLoadsNestedFallbacksAndSkipsIgnoredFolders()
    {
        using var directory = new TempDirectory();
        Write(directory.Path, "AGENTS.md", "Root guidance");
        Write(directory.Path, "CLAUDE.md", "Root fallback should lose");
        Write(directory.Path, "src/AGENTS.md", "Nested guidance");
        Write(directory.Path, "other/CLAUDE.md", "Fallback guidance");
        Write(directory.Path, "bin/AGENTS.md", "Ignored build guidance");
        Write(directory.Path, "a/b/c/d/e/AGENTS.md", "Too deep guidance");

        var service = new WorkspaceInstructionsService();
        var loaded = await service.LoadAsync(directory.Path);

        Assert.Equal(
            ["AGENTS.md", "other/CLAUDE.md", "src/AGENTS.md"],
            loaded.Files.Select(file => file.RelativePath).ToArray());
        Assert.Equal("Root guidance", loaded.Files[0].Content);
        Assert.Equal("Fallback guidance", loaded.Files[1].Content);
        Assert.Equal("Nested guidance", loaded.Files[2].Content);
        Assert.DoesNotContain(loaded.Files, file => file.RelativePath.Contains("bin/", StringComparison.Ordinal));
        Assert.DoesNotContain(loaded.Files, file => file.RelativePath.Contains("a/b/c", StringComparison.Ordinal));

        var formatted = WorkspaceInstructionsService.Format(loaded);
        Assert.Contains("<repository_instructions path=\"AGENTS.md\">", formatted, StringComparison.Ordinal);
        Assert.Contains("Root guidance", formatted, StringComparison.Ordinal);
        Assert.Contains("<repository_instructions path=\"src/AGENTS.md\">", formatted, StringComparison.Ordinal);
        Assert.Contains("Nested guidance", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_SkipsOversizedAndBinaryFilesAndReportsReasons()
    {
        using var directory = new TempDirectory();
        Write(directory.Path, "AGENTS.md", new string('a', WorkspaceInstructionsService.MaxFileBytes + 10));
        Write(directory.Path, "nested/AGENTS.md", "ok\0binary");

        var loaded = await new WorkspaceInstructionsService().LoadAsync(directory.Path);

        Assert.Empty(loaded.Files);
        Assert.Contains(loaded.Skipped, item => item.StartsWith("AGENTS.md (", StringComparison.Ordinal));
        Assert.Contains(loaded.Skipped, item => item.StartsWith("nested/AGENTS.md (", StringComparison.Ordinal));
        Assert.Equal(string.Empty, WorkspaceInstructionsService.Format(loaded));
    }

    [Fact]
    public async Task LoadAsync_UsesClaudeMdWhenAgentsMdIsAbsentAndHandlesMissingWorkspace()
    {
        using var directory = new TempDirectory();
        Write(directory.Path, "CLAUDE.md", "\uFEFF  Claude guidance  ");

        var loaded = await new WorkspaceInstructionsService().LoadAsync(directory.Path);
        var missing = await new WorkspaceInstructionsService().LoadAsync(Path.Combine(directory.Path, "missing"));

        var file = Assert.Single(loaded.Files);
        Assert.Equal("CLAUDE.md", file.RelativePath);
        Assert.Equal("Claude guidance", file.Content);
        Assert.True(loaded.HasInstructions);
        Assert.Empty(missing.Files);
        Assert.Empty(missing.Skipped);
    }

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
