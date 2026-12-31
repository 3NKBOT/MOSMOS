using System.Text;
using MOSMOS.Models;

namespace MOSMOS.Tools.Editing;

/// <summary>Result of loading a workspace image for a user message.</summary>
public sealed record WorkspaceImageLoadResult
{
    public required bool Success { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public string RelativePath { get; init; } = string.Empty;

    public string FullPath { get; init; } = string.Empty;

    public ImageAttachment? Image { get; init; }

    public long SizeBytes { get; init; }

    /// <summary>True when the image was explicitly attached from outside the active workspace.</summary>
    public bool IsExternal { get; init; }

    public static WorkspaceImageLoadResult Fail(
        string code,
        string message,
        string relativePath = "",
        string fullPath = "",
        bool isExternal = false) => new()
    {
        Success = false,
        ErrorCode = code,
        ErrorMessage = message,
        RelativePath = relativePath,
        FullPath = fullPath,
        IsExternal = isExternal,
    };
}

/// <summary>
/// Loads PNG, JPEG, WebP or GIF images. Workspace loads enforce the same containment and reparse-point checks as text
/// editing; explicit external loads skip containment but keep extension, size and magic-byte validation.
/// </summary>
public static class WorkspaceImageLoader
{
    public static async Task<WorkspaceImageLoadResult> LoadAsync(
        string workspaceRoot,
        string path,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var resolver = new WorkspacePathResolver(workspaceRoot);
            var fullPath = resolver.Resolve(path);
            var relative = WorkspaceEnumeration.ToRelative(resolver.Root, fullPath);
            return await LoadResolvedAsync(fullPath, relative, isExternal: false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is WorkspaceAccessException or UnauthorizedAccessException or IOException or NotSupportedException or ArgumentException)
        {
            var code = ex is WorkspaceAccessException or UnauthorizedAccessException ? "access_denied" : ex is IOException ? "io_error" : "invalid_path";
            return WorkspaceImageLoadResult.Fail(code, ex.Message);
        }
    }

    public static async Task<WorkspaceImageLoadResult> LoadExternalAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var raw = path?.Trim() ?? string.Empty;
            if (raw.Length == 0)
            {
                return WorkspaceImageLoadResult.Fail("invalid_path", "The image path is empty.", isExternal: true);
            }

            if (raw.Contains('\0'))
            {
                return WorkspaceImageLoadResult.Fail("invalid_path", "The image path contains a null character.", isExternal: true);
            }

            var fullPath = Path.GetFullPath(raw);
            return await LoadResolvedAsync(fullPath, fullPath, isExternal: true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException or ArgumentException or PathTooLongException)
        {
            var code = ex is UnauthorizedAccessException ? "access_denied" : ex is IOException ? "io_error" : "invalid_path";
            return WorkspaceImageLoadResult.Fail(code, ex.Message, isExternal: true);
        }
    }

    private static async Task<WorkspaceImageLoadResult> LoadResolvedAsync(
        string fullPath,
        string displayPath,
        bool isExternal,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(fullPath))
        {
            return WorkspaceImageLoadResult.Fail(
                "is_directory",
                $"'{displayPath}' is a directory, not an image file.",
                displayPath,
                fullPath,
                isExternal);
        }

        if (!File.Exists(fullPath))
        {
            return WorkspaceImageLoadResult.Fail(
                "not_found",
                $"'{displayPath}' does not exist.",
                displayPath,
                fullPath,
                isExternal);
        }

        var extension = Path.GetExtension(fullPath);
        var mediaType = ImageAttachmentRules.MediaTypeForExtension(extension);
        if (mediaType is null)
        {
            return WorkspaceImageLoadResult.Fail(
                "unsupported_image_type",
                $"'{displayPath}' is not a supported image. Use PNG, JPEG, WebP or GIF.",
                displayPath,
                fullPath,
                isExternal);
        }

        var info = new FileInfo(fullPath);
        if (info.Length <= 0)
        {
            return WorkspaceImageLoadResult.Fail(
                "empty_image",
                $"'{displayPath}' is empty.",
                displayPath,
                fullPath,
                isExternal);
        }

        if (info.Length > ImageAttachmentRules.MaximumBytesPerImage)
        {
            return WorkspaceImageLoadResult.Fail(
                "file_too_large",
                $"'{displayPath}' is {info.Length} bytes; each image is limited to {ImageAttachmentRules.MaximumBytesPerImage / (1024 * 1024)} MB.",
                displayPath,
                fullPath,
                isExternal);
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        if (bytes.Length > ImageAttachmentRules.MaximumBytesPerImage)
        {
            return WorkspaceImageLoadResult.Fail(
                "file_too_large",
                $"'{displayPath}' exceeds the {ImageAttachmentRules.MaximumBytesPerImage / (1024 * 1024)} MB image limit.",
                displayPath,
                fullPath,
                isExternal);
        }

        if (!HasExpectedSignature(bytes, mediaType))
        {
            return WorkspaceImageLoadResult.Fail(
                "invalid_image",
                $"'{displayPath}' does not contain valid {mediaType} image data.",
                displayPath,
                fullPath,
                isExternal);
        }

        var attachment = new ImageAttachment(mediaType, Convert.ToBase64String(bytes), displayPath);
        if (!ImageAttachmentRules.TryValidate(attachment, out var validationError))
        {
            return WorkspaceImageLoadResult.Fail(
                "invalid_image",
                $"'{displayPath}': {validationError}",
                displayPath,
                fullPath,
                isExternal);
        }

        return new WorkspaceImageLoadResult
        {
            Success = true,
            RelativePath = displayPath,
            FullPath = fullPath,
            Image = attachment,
            SizeBytes = bytes.Length,
            IsExternal = isExternal,
        };
    }

    private static bool HasExpectedSignature(byte[] bytes, string mediaType) => mediaType switch
    {
        "image/png" => bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A,
        "image/jpeg" => bytes.Length >= 3
            && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
        "image/gif" => bytes.Length >= 6
            && (Encoding.ASCII.GetString(bytes, 0, 6) is "GIF87a" or "GIF89a"),
        "image/webp" => bytes.Length >= 12
            && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P',
        _ => false,
    };
}
