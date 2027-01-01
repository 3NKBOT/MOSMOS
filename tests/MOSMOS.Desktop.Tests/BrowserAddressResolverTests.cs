using System.IO;
using MOSMOS.Desktop;

namespace MOSMOS.Desktop.Tests;

public sealed class BrowserAddressResolverTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "mosmos-browser-tests-" + Guid.NewGuid().ToString("N"));

    public BrowserAddressResolverTests()
    {
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_workspace))
            {
                Directory.Delete(_workspace, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the test folder.
        }
    }

    [Theory]
    [InlineData("index.html", true)]
    [InlineData("PAGE.HTM", true)]
    [InlineData("page.xhtml", true)]
    [InlineData("\"my page.html\"", true)]
    [InlineData("index.txt", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsHtmlFile_RecognizesHtmlExtensions(string? path, bool expected)
    {
        Assert.Equal(expected, BrowserAddressResolver.IsHtmlFile(path));
    }

    [Fact]
    public void TryResolve_AbsoluteExistingFile_ReturnsLocalFile()
    {
        var file = Path.Combine(_workspace, "page.html");
        File.WriteAllText(file, "<html></html>");

        var ok = BrowserAddressResolver.TryResolve(file, null, out var target, out var error);

        Assert.True(ok, error);
        Assert.Equal(BrowserTargetKind.LocalFile, target.Kind);
        Assert.Equal(Path.GetFullPath(file), target.LocalFilePath);
        Assert.Equal(Path.GetFullPath(file), target.Address);
        Assert.True(target.Uri.IsFile);
    }

    [Fact]
    public void TryResolve_WorkspaceRelativeFile_ResolvesAgainstWorkspace()
    {
        var file = Path.Combine(_workspace, "site", "index.html");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "<html></html>");

        var ok = BrowserAddressResolver.TryResolve("site/index.html", _workspace, out var target, out var error);

        Assert.True(ok, error);
        Assert.Equal(BrowserTargetKind.LocalFile, target.Kind);
        Assert.Equal(Path.GetFullPath(file), target.LocalFilePath);
    }

    [Fact]
    public void TryResolve_DirectoryWithIndex_OpensIndexHtml()
    {
        var index = Path.Combine(_workspace, "index.html");
        File.WriteAllText(index, "<html></html>");

        var ok = BrowserAddressResolver.TryResolve(_workspace, null, out var target, out var error);

        Assert.True(ok, error);
        Assert.Equal(BrowserTargetKind.LocalFile, target.Kind);
        Assert.Equal(Path.GetFullPath(index), target.LocalFilePath);
    }

    [Fact]
    public void TryResolve_MissingRelativeHtml_ReportsFileNotFound()
    {
        var ok = BrowserAddressResolver.TryResolve("missing/page.html", _workspace, out _, out var error);

        Assert.False(ok);
        Assert.Contains("File not found", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryResolve_RelativePathWithoutWorkspace_ReportsError()
    {
        var ok = BrowserAddressResolver.TryResolve("page.html", null, out _, out var error);

        Assert.False(ok);
        Assert.Contains("relative path", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryResolve_FileUri_ReturnsLocalFile()
    {
        var file = Path.Combine(_workspace, "uri page.html");
        File.WriteAllText(file, "<html></html>");
        var uri = new Uri(file).AbsoluteUri;

        var ok = BrowserAddressResolver.TryResolve(uri, null, out var target, out var error);

        Assert.True(ok, error);
        Assert.Equal(BrowserTargetKind.LocalFile, target.Kind);
        Assert.Equal(Path.GetFullPath(file), target.LocalFilePath);
    }

    [Fact]
    public void TryResolve_HttpsAddress_PreservesWebTarget()
    {
        var ok = BrowserAddressResolver.TryResolve("https://example.com/docs?q=1#top", null, out var target, out var error);

        Assert.True(ok, error);
        Assert.Equal(BrowserTargetKind.Web, target.Kind);
        Assert.Equal("https://example.com/docs?q=1#top", target.Address);
        Assert.Null(target.LocalFilePath);
    }

    [Theory]
    [InlineData("example.com", "https://example.com/")]
    [InlineData("example.com:8080/path", "https://example.com:8080/path")]
    [InlineData("localhost:3000", "http://localhost:3000/")]
    [InlineData("192.168.1.20:8080/ui", "http://192.168.1.20:8080/ui")]
    [InlineData("//example.com/asset", "https://example.com/asset")]
    public void TryResolve_BareHosts_AddsScheme(string input, string expectedAddress)
    {
        var ok = BrowserAddressResolver.TryResolve(input, null, out var target, out var error);

        Assert.True(ok, error);
        Assert.Equal(BrowserTargetKind.Web, target.Kind);
        Assert.Equal(expectedAddress, target.Address);
    }

    [Fact]
    public void TryResolve_PlainText_CreatesSearchTarget()
    {
        var ok = BrowserAddressResolver.TryResolve("how to center css", null, out var target, out var error);

        Assert.True(ok, error);
        Assert.Equal(BrowserTargetKind.Search, target.Kind);
        Assert.StartsWith("https://duckduckgo.com/?q=how%20to%20center%20css", target.Address, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("mailto:someone@example.com")]
    [InlineData("ftp://example.com/file")]
    public void TryResolve_UnsupportedScheme_IsRejected(string input)
    {
        var ok = BrowserAddressResolver.TryResolve(input, null, out _, out var error);

        Assert.False(ok);
        Assert.Contains("Only http, https and local file addresses are supported", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryResolve_EmptyInput_IsRejected()
    {
        var ok = BrowserAddressResolver.TryResolve("   ", _workspace, out _, out var error);

        Assert.False(ok);
        Assert.Contains("Enter a web address", error, StringComparison.Ordinal);
    }
}
