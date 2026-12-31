using System.Diagnostics;
using System.Text;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Editing;

namespace MOSMOS.Tests.Tools;

public sealed class WorkspaceImageLoaderTests
{
    [Theory]
    [InlineData(".png", "image/png")]
    [InlineData(".jpg", "image/jpeg")]
    [InlineData(".jpeg", "image/jpeg")]
    [InlineData(".gif", "image/gif")]
    [InlineData(".webp", "image/webp")]
    public async Task LoadAsync_LoadsSupportedImageTypesInsideWorkspace(string extension, string expectedMediaType)
    {
        using var workspace = new TempDirectory();
        var bytes = BuildImageBytes(expectedMediaType);
        var relativePath = "assets/pic" + extension;
        var fullPath = Path.Combine(workspace.Path, "assets", "pic" + extension);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, bytes);

        var result = await WorkspaceImageLoader.LoadAsync(workspace.Path, relativePath);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Null(result.ErrorCode);
        Assert.Equal(relativePath, result.RelativePath);
        Assert.Equal(Path.GetFullPath(fullPath), result.FullPath);
        Assert.Equal(bytes.Length, result.SizeBytes);
        Assert.NotNull(result.Image);
        Assert.Equal(expectedMediaType, result.Image!.MediaType);
        Assert.Equal(Convert.ToBase64String(bytes), result.Image.Base64Data);
        Assert.Equal(relativePath, result.Image.Name);
        Assert.True(ImageAttachmentRules.TryValidate(result.Image, out var error), error);
    }

    [Fact]
    public async Task LoadAsync_RejectsPathsOutsideWorkspace()
    {
        using var workspace = new TempDirectory();
        using var outsideDirectory = new TempDirectory();
        var outsideName = Path.GetFileName(outsideDirectory.Path);
        var outsideFile = Path.Combine(outsideDirectory.Path, "outside.png");
        await File.WriteAllBytesAsync(outsideFile, BuildImageBytes("image/png"));

        string[] rejectedPaths =
        [
            $"../{outsideName}/outside.png",
            $"nested/../../{outsideName}/outside.png",
            outsideFile,
            "CON",
            "pic.png:stream",
        ];

        foreach (var path in rejectedPaths)
        {
            var result = await WorkspaceImageLoader.LoadAsync(workspace.Path, path);
            Assert.False(result.Success, $"Image loader accepted '{path}'.");
            Assert.Equal("access_denied", result.ErrorCode);
            Assert.Null(result.Image);
        }
    }

    [Fact]
    public async Task LoadAsync_RejectsImagesThroughAJunctionToOutsideDirectory()
    {
        using var workspace = new TempDirectory();
        using var outsideDirectory = new TempDirectory();
        var outsideFile = Path.Combine(outsideDirectory.Path, "secret.png");
        await File.WriteAllBytesAsync(outsideFile, BuildImageBytes("image/png"));
        var link = Path.Combine(workspace.Path, "linked");
        if (!TryCreateJunction(link, outsideDirectory.Path))
        {
            return;
        }

        try
        {
            var result = await WorkspaceImageLoader.LoadAsync(workspace.Path, "linked/secret.png");

            Assert.False(result.Success);
            Assert.Equal("access_denied", result.ErrorCode);
            Assert.Null(result.Image);
        }
        finally
        {
            TryDeleteJunction(link);
        }
    }

    [Fact]
    public async Task LoadAsync_ReportsSpecificFailureCodesForInvalidTargets()
    {
        using var workspace = new TempDirectory();
        var assets = Path.Combine(workspace.Path, "assets");
        Directory.CreateDirectory(Path.Combine(assets, "folder"));

        var missing = await WorkspaceImageLoader.LoadAsync(workspace.Path, "missing.png");
        Assert.False(missing.Success);
        Assert.Equal("not_found", missing.ErrorCode);

        var directory = await WorkspaceImageLoader.LoadAsync(workspace.Path, "assets/folder");
        Assert.False(directory.Success);
        Assert.Equal("is_directory", directory.ErrorCode);

        var textFile = Path.Combine(assets, "notes.txt");
        await File.WriteAllTextAsync(textFile, "plain text");
        var unsupported = await WorkspaceImageLoader.LoadAsync(workspace.Path, "assets/notes.txt");
        Assert.False(unsupported.Success);
        Assert.Equal("unsupported_image_type", unsupported.ErrorCode);

        var emptyFile = Path.Combine(assets, "empty.png");
        await File.WriteAllBytesAsync(emptyFile, []);
        var empty = await WorkspaceImageLoader.LoadAsync(workspace.Path, "assets/empty.png");
        Assert.False(empty.Success);
        Assert.Equal("empty_image", empty.ErrorCode);

        var fakeFile = Path.Combine(assets, "fake.png");
        await File.WriteAllTextAsync(fakeFile, "this is not a PNG image");
        var invalid = await WorkspaceImageLoader.LoadAsync(workspace.Path, "assets/fake.png");
        Assert.False(invalid.Success);
        Assert.Equal("invalid_image", invalid.ErrorCode);

        var hugeBytes = new byte[ImageAttachmentRules.MaximumBytesPerImage + 1];
        BuildImageBytes("image/png").CopyTo(hugeBytes, 0);
        var hugeFile = Path.Combine(assets, "huge.png");
        await File.WriteAllBytesAsync(hugeFile, hugeBytes);
        var tooLarge = await WorkspaceImageLoader.LoadAsync(workspace.Path, "assets/huge.png");
        Assert.False(tooLarge.Success);
        Assert.Equal("file_too_large", tooLarge.ErrorCode);
        Assert.Null(tooLarge.Image);

        var wrongContentType = Path.Combine(assets, "photo.png");
        await File.WriteAllBytesAsync(wrongContentType, BuildImageBytes("image/jpeg"));
        var wrongSignature = await WorkspaceImageLoader.LoadAsync(workspace.Path, "assets/photo.png");
        Assert.False(wrongSignature.Success);
        Assert.Equal("invalid_image", wrongSignature.ErrorCode);
    }

    [Fact]
    public async Task LoadAsync_WithCancelledToken_IsRethrown()
    {
        using var workspace = new TempDirectory();
        var fullPath = Path.Combine(workspace.Path, "pic.png");
        await File.WriteAllBytesAsync(fullPath, BuildImageBytes("image/png"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WorkspaceImageLoader.LoadAsync(workspace.Path, "pic.png", cts.Token));
    }

    private static byte[] BuildImageBytes(string mediaType)
    {
        return mediaType switch
        {
            "image/png" => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D],
            "image/jpeg" => [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46],
            "image/gif" => Encoding.ASCII.GetBytes("GIF89a").Concat(new byte[] { 0x01, 0x00, 0x01, 0x00 }).ToArray(),
            "image/webp" => Encoding.ASCII.GetBytes("RIFF")
                .Concat(new byte[] { 0x04, 0x00, 0x00, 0x00 })
                .Concat(Encoding.ASCII.GetBytes("WEBP"))
                .Concat(new byte[] { 0x01, 0x02, 0x03, 0x04 })
                .ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(mediaType), mediaType, "Unsupported test media type."),
        };
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(10_000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }

            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void TryDeleteJunction(string linkPath)
    {
        try
        {
            if (Directory.Exists(linkPath))
            {
                Directory.Delete(linkPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup for the test junction.
        }
    }
}
