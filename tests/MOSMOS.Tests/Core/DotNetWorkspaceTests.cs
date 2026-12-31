using MOSMOS.Core.Agents;

namespace MOSMOS.Tests.Core;

public sealed class DotNetWorkspaceTests
{
    [Fact]
    public void EmptyOrStaticSiteWorkspace_HasNoDotNetProject()
    {
        using var workspace = new TempDirectory();
        Assert.False(DotNetWorkspace.HasDotNetProject(workspace.Path));
        Assert.Null(DotNetWorkspace.FindUniqueTarget(workspace.Path));

        File.WriteAllText(Path.Combine(workspace.Path, "index.html"), "<html></html>");
        Assert.False(DotNetWorkspace.HasDotNetProject(workspace.Path));
        Assert.False(DotNetWorkspace.HasRootTarget(workspace.Path));
    }

    [Fact]
    public void NestedProjectWithinTwoFolders_IsDetectedButIgnoredFoldersAndDeeperProjectsAreNot()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, "src", "App"));
        File.WriteAllText(Path.Combine(workspace.Path, "src", "App", "App.csproj"), "<Project />");

        Directory.CreateDirectory(Path.Combine(workspace.Path, "src", "App", "bin", "Debug"));
        File.WriteAllText(Path.Combine(workspace.Path, "src", "App", "bin", "Debug", "Ignored.csproj"), "<Project />");
        Directory.CreateDirectory(Path.Combine(workspace.Path, "a", "b", "c"));
        File.WriteAllText(Path.Combine(workspace.Path, "a", "b", "c", "TooDeep.csproj"), "<Project />");

        Assert.True(DotNetWorkspace.HasDotNetProject(workspace.Path));
        Assert.Equal(["src/App/App.csproj"], DotNetWorkspace.FindBuildTargets(workspace.Path));
        Assert.Equal("src/App/App.csproj", DotNetWorkspace.FindUniqueTarget(workspace.Path));
        Assert.False(DotNetWorkspace.HasRootTarget(workspace.Path));
    }

    [Fact]
    public void SolutionsArePreferredOverProjects_AndMultipleTargetsHaveNoUniqueTarget()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(workspace.Path, "App"));
        Directory.CreateDirectory(Path.Combine(workspace.Path, "Tests"));
        File.WriteAllText(Path.Combine(workspace.Path, "App", "App.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(workspace.Path, "Tests", "Tests.csproj"), "<Project />");

        Assert.Null(DotNetWorkspace.FindUniqueTarget(workspace.Path));
        Assert.Equal(["App/App.csproj", "Tests/Tests.csproj"], DotNetWorkspace.FindBuildTargets(workspace.Path));

        File.WriteAllText(Path.Combine(workspace.Path, "All.slnx"), "<Solution />");
        Assert.True(DotNetWorkspace.HasRootTarget(workspace.Path));
        Assert.Equal(["All.slnx"], DotNetWorkspace.FindBuildTargets(workspace.Path));
        Assert.Equal("All.slnx", DotNetWorkspace.FindUniqueTarget(workspace.Path));
    }

    [Theory]
    [InlineData("Program.cs", true)]
    [InlineData("src/App.csproj", true)]
    [InlineData("App.slnx", true)]
    [InlineData("Pages/Index.razor", true)]
    [InlineData("login.html", false)]
    [InlineData("styles/site.css", false)]
    [InlineData("app.js", false)]
    [InlineData("README.md", false)]
    public void SourceOrProjectFileClassification_IsScopedToDotNetFiles(string path, bool expected)
    {
        Assert.Equal(expected, DotNetWorkspace.IsDotNetSourceOrProjectFile(path));
    }
}
