using MOSMOS.Tools;
using MOSMOS.Tools.Editing;

namespace MOSMOS.Tests.Tools;

public sealed class ExternalAttachmentLoaderTests
{
    [Fact]
    public async Task LoadTextAsync_LoadsFileOutsideWorkspaceAsSnapshot()
    {
        using var workspace = new TempDirectory();
        using var outside = new TempDirectory();
        var file = Path.Combine(outside.Path, "notes.md");
        await File.WriteAllTextAsync(file, "hello external\n");

        var result = await ExternalAttachmentLoader.LoadTextAsync(file);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.IsExternal);
        Assert.True(result.Exists);
        Assert.Equal("hello external\n", result.Content);
        Assert.Equal(Path.GetFullPath(file), result.FullPath);
        Assert.Equal(Path.GetFullPath(file), result.RelativePath);
        Assert.Equal(FileHashes.Sha256OfText("hello external\n"), result.Sha256);
        Assert.Equal("UTF-8", result.EncodingName);
        Assert.Equal(new FileInfo(file).Length, result.SizeBytes);
    }

    [Fact]
    public void TryResolvePath_ClassifiesWorkspaceInsideAndExternalPaths()
    {
        using var workspace = new TempDirectory();
        using var outside = new TempDirectory();
        var insideFile = Path.Combine(workspace.Path, "src", "app.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(insideFile)!);
        File.WriteAllText(insideFile, "class App { }");
        var outsideFile = Path.Combine(outside.Path, "outside.txt");
        File.WriteAllText(outsideFile, "outside");

        Assert.True(ExternalAttachmentLoader.TryResolvePath(workspace.Path, "src/app.cs", out var relativeFull, out _));
        Assert.Equal(Path.GetFullPath(insideFile), relativeFull);
        Assert.True(ExternalAttachmentLoader.IsInsideWorkspace(workspace.Path, relativeFull));

        Assert.True(ExternalAttachmentLoader.TryResolvePath(workspace.Path, "../" + Path.GetFileName(outside.Path) + "/outside.txt", out var traversalFull, out _));
        Assert.Equal(Path.GetFullPath(outsideFile), traversalFull);
        Assert.False(ExternalAttachmentLoader.IsInsideWorkspace(workspace.Path, traversalFull));

        Assert.True(ExternalAttachmentLoader.TryResolvePath(workspace.Path, outsideFile, out var absoluteFull, out _));
        Assert.False(ExternalAttachmentLoader.IsInsideWorkspace(workspace.Path, absoluteFull));

        Assert.True(ExternalAttachmentLoader.TryResolvePath(null, outsideFile, out var noWorkspaceFull, out _));
        Assert.False(ExternalAttachmentLoader.IsInsideWorkspace(null, noWorkspaceFull));

        Assert.False(ExternalAttachmentLoader.TryResolvePath(null, "relative.txt", out _, out var error));
        Assert.Contains("absolute path", error, StringComparison.Ordinal);

        Assert.False(ExternalAttachmentLoader.TryResolvePath(workspace.Path, "bad\0name", out _, out var nulError));
        Assert.Contains("null character", nulError, StringComparison.Ordinal);

        Assert.False(ExternalAttachmentLoader.TryResolvePath(workspace.Path, "   ", out _, out _));
    }

    [Fact]
    public async Task LoadTextAsync_ReportsInvalidExternalTargets()
    {
        using var temp = new TempDirectory();
        var directory = Path.Combine(temp.Path, "folder");
        Directory.CreateDirectory(directory);

        var directoryResult = await ExternalAttachmentLoader.LoadTextAsync(directory);
        Assert.False(directoryResult.Success);
        Assert.Equal("is_directory", directoryResult.ErrorCode);
        Assert.True(directoryResult.IsExternal);

        var missing = await ExternalAttachmentLoader.LoadTextAsync(Path.Combine(temp.Path, "missing.txt"));
        Assert.False(missing.Success);
        Assert.Equal("not_found", missing.ErrorCode);

        var binary = Path.Combine(temp.Path, "binary.bin");
        await File.WriteAllBytesAsync(binary, [0x00, 0x01, 0x02, 0x03]);
        var binaryResult = await ExternalAttachmentLoader.LoadTextAsync(binary);
        Assert.False(binaryResult.Success);
        Assert.Equal("binary_file", binaryResult.ErrorCode);

        var legacy = Path.Combine(temp.Path, "legacy.txt");
        await File.WriteAllBytesAsync(legacy, [0x80, 0x81, 0x82]);
        var encodingResult = await ExternalAttachmentLoader.LoadTextAsync(legacy);
        Assert.False(encodingResult.Success);
        Assert.Equal("unsupported_encoding", encodingResult.ErrorCode);

        var huge = Path.Combine(temp.Path, "huge.txt");
        await File.WriteAllBytesAsync(huge, new byte[TextFileCodec.MaximumTextBytes + 1]);
        var hugeResult = await ExternalAttachmentLoader.LoadTextAsync(huge);
        Assert.False(hugeResult.Success);
        Assert.Equal("file_too_large", hugeResult.ErrorCode);
    }

    [Fact]
    public async Task LoadImageAsync_LoadsExternalImageAndRejectsInvalidOnes()
    {
        using var workspace = new TempDirectory();
        using var outside = new TempDirectory();
        var png = Path.Combine(outside.Path, "photo.png");
        await File.WriteAllBytesAsync(png, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00]);

        var result = await ExternalAttachmentLoader.LoadImageAsync(png);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.IsExternal);
        Assert.Equal(Path.GetFullPath(png), result.FullPath);
        Assert.Equal(Path.GetFullPath(png), result.RelativePath);
        Assert.Equal("image/png", result.Image!.MediaType);
        Assert.Equal(Path.GetFullPath(png), result.Image.Name);

        var workspaceLoader = await WorkspaceImageLoader.LoadAsync(workspace.Path, png);
        Assert.False(workspaceLoader.Success);
        Assert.Equal("access_denied", workspaceLoader.ErrorCode);

        var fake = Path.Combine(outside.Path, "fake.png");
        await File.WriteAllTextAsync(fake, "not an image");
        var invalid = await ExternalAttachmentLoader.LoadImageAsync(fake);
        Assert.False(invalid.Success);
        Assert.Equal("invalid_image", invalid.ErrorCode);

        var missing = await ExternalAttachmentLoader.LoadImageAsync(Path.Combine(outside.Path, "missing.png"));
        Assert.False(missing.Success);
        Assert.Equal("not_found", missing.ErrorCode);
    }
}
