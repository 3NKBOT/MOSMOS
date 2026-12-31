using MOSMOS.Tools;

namespace MOSMOS.Tests.Tools;

public sealed class WorkspaceFileLocatorTests : IDisposable
{
    private readonly TempDirectory _workspace = new();

    public WorkspaceFileLocatorTests()
    {
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "firmware", "src"));
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "tools", "src"));
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "node_modules", "pkg"));
        File.WriteAllText(Path.Combine(_workspace.Path, "README.md"), "# Demo\n");
        File.WriteAllText(Path.Combine(_workspace.Path, "firmware", "src", "main.cpp"), "int main() {}\n");
        File.WriteAllText(Path.Combine(_workspace.Path, "tools", "src", "helper.py"), "print(1)\n");
        File.WriteAllText(Path.Combine(_workspace.Path, "node_modules", "pkg", "main.cpp"), "ignored\n");
        File.WriteAllText(Path.Combine(_workspace.Path, "node_modules", "pkg", "ignored_only.txt"), "ignored\n");
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void FindRelativePath_BareFileName_FindsNestedFile()
    {
        Assert.Equal("firmware/src/main.cpp", WorkspaceFileLocator.FindRelativePath(_workspace.Path, "main.cpp"));
    }

    [Fact]
    public void FindRelativePath_CaseInsensitiveAndBackslashInput_AreNormalized()
    {
        Assert.Equal("firmware/src/main.cpp", WorkspaceFileLocator.FindRelativePath(_workspace.Path, "MAIN.CPP"));
        Assert.Equal("firmware/src/main.cpp", WorkspaceFileLocator.FindRelativePath(_workspace.Path, @"src\main.cpp"));
        Assert.Equal("firmware/src/main.cpp", WorkspaceFileLocator.FindRelativePath(_workspace.Path, @"SRC\MAIN.CPP"));
        Assert.Equal("tools/src/helper.py", WorkspaceFileLocator.FindRelativePath(_workspace.Path, "./helper.py"));
    }

    [Fact]
    public void FindRelativePath_PartialPath_MatchesOnSegmentBoundaryOnly()
    {
        Assert.Equal("firmware/src/main.cpp", WorkspaceFileLocator.FindRelativePath(_workspace.Path, "src/main.cpp"));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, "rc/main.cpp"));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, "in.cpp"));
    }

    [Fact]
    public void FindRelativePath_PrefersTheShallowestMatch()
    {
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "deep", "nested", "dir"));
        File.WriteAllText(Path.Combine(_workspace.Path, "deep", "nested", "dir", "unique.txt"), "deep\n");
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "a"));
        File.WriteAllText(Path.Combine(_workspace.Path, "a", "unique.txt"), "shallow\n");

        Assert.Equal("a/unique.txt", WorkspaceFileLocator.FindRelativePath(_workspace.Path, "unique.txt"));
    }

    [Fact]
    public void FindRelativePath_ExistingRootFile_ReturnsNullSoCallerResolvesItDirectly()
    {
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, "README.md"));
    }

    [Fact]
    public void FindRelativePath_SkipsIgnoredDirectories()
    {
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, "ignored_only.txt"));
        Assert.Equal("firmware/src/main.cpp", WorkspaceFileLocator.FindRelativePath(_workspace.Path, "main.cpp"));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, "nope.txt"));
    }

    [Fact]
    public void FindRelativePath_RejectsAbsoluteTraversalAndInvalidCandidates()
    {
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, Path.Combine(_workspace.Path, "firmware", "src", "main.cpp")));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, "../outside.txt"));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, "a/../../b.txt"));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, ""));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, "main.cpp:hidden"));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(_workspace.Path, null));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(null, "main.cpp"));
        Assert.Null(WorkspaceFileLocator.FindRelativePath(Path.Combine(_workspace.Path, "missing"), "main.cpp"));
    }
}
