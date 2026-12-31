using MOSMOS.Models;
using MOSMOS.Tools.Changes;

namespace MOSMOS.Tools.Editing;

/// <summary>
/// Loads files the user explicitly attaches from outside the active workspace. External attachments are read-only
/// prompt context snapshots only; agent tools stay confined to the workspace through <see cref="WorkspacePathResolver"/>.
/// </summary>
public static class ExternalAttachmentLoader
{
    /// <summary>
    /// Resolves a user-supplied attachment path. Relative paths resolve against the workspace when one is open;
    /// absolute paths work anywhere, including when no workspace is connected.
    /// </summary>
    public static bool TryResolvePath(string? workspaceRoot, string? path, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        var raw = path?.Trim() ?? string.Empty;
        if (raw.Length == 0)
        {
            error = "is empty";
            return false;
        }

        if (raw.Contains('\0'))
        {
            error = "contains a null character";
            return false;
        }

        try
        {
            if (Path.IsPathRooted(raw))
            {
                fullPath = Path.GetFullPath(raw);
            }
            else if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                fullPath = Path.GetFullPath(Path.Combine(workspaceRoot, raw));
            }
            else
            {
                error = "is a relative path and no project folder is open; use an absolute path";
                return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "is not a valid path";
            return false;
        }

        return true;
    }

    /// <summary>Lexical containment check; workspace loading still enforces link and reparse-point safety.</summary>
    public static bool IsInsideWorkspace(string? workspaceRoot, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return false;
        }

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
            var candidate = Path.GetFullPath(fullPath);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(candidate, root, comparison))
            {
                return true;
            }

            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            return candidate.StartsWith(prefix, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Loads an external PNG, JPEG, WebP or GIF image using the same validation as workspace images.</summary>
    public static Task<WorkspaceImageLoadResult> LoadImageAsync(string path, CancellationToken cancellationToken = default) =>
        WorkspaceImageLoader.LoadExternalAsync(path, cancellationToken);

    /// <summary>Loads a text file from anywhere on disk with the same size, binary and encoding checks as the editor.</summary>
    public static async Task<EditorFileLoadResult> LoadTextAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            var raw = path?.Trim() ?? string.Empty;
            if (raw.Length == 0)
            {
                return ExternalFail("invalid_path", "The file path is empty.");
            }

            if (raw.Contains('\0'))
            {
                return ExternalFail("invalid_path", $"'{raw}' contains a null character.");
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(raw);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return ExternalFail("invalid_path", $"'{raw}' is not a valid path: {ex.Message}", raw, raw);
            }

            if (Directory.Exists(fullPath))
            {
                return ExternalFail("is_directory", $"'{fullPath}' is a directory; choose a file.", fullPath, fullPath);
            }

            if (!File.Exists(fullPath))
            {
                return ExternalFail("not_found", $"'{fullPath}' does not exist.", fullPath, fullPath);
            }

            var info = new FileInfo(fullPath);
            if (info.Length > TextFileCodec.MaximumTextBytes)
            {
                return ExternalFail(
                    "file_too_large",
                    $"'{fullPath}' is {info.Length} bytes; attachments are limited to {TextFileCodec.MaximumTextBytes} bytes.",
                    fullPath,
                    fullPath);
            }

            var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (bytes.Length > TextFileCodec.MaximumTextBytes)
            {
                return ExternalFail(
                    "file_too_large",
                    $"'{fullPath}' exceeds the {TextFileCodec.MaximumTextBytes} byte attachment limit.",
                    fullPath,
                    fullPath);
            }

            DecodedTextFile decoded;
            try
            {
                decoded = TextFileCodec.Decode(bytes);
            }
            catch (NotSupportedException ex)
            {
                var code = TextFileCodec.LooksBinary(bytes) ? "binary_file" : "unsupported_encoding";
                return ExternalFail(code, $"'{fullPath}' cannot be included as text: {ex.Message}", fullPath, fullPath);
            }

            return new EditorFileLoadResult
            {
                Success = true,
                RelativePath = fullPath,
                FullPath = fullPath,
                Exists = true,
                Content = decoded.Text,
                Sha256 = FileHashes.Sha256(bytes),
                EncodingName = TextFileCodec.EncodingDisplayName(decoded.Encoding),
                HasBom = decoded.HasBom,
                SizeBytes = bytes.Length,
                IsExternal = true,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException or ArgumentException or PathTooLongException)
        {
            var code = ex is UnauthorizedAccessException ? "access_denied" : ex is IOException ? "io_error" : "invalid_path";
            return ExternalFail(code, $"'{path}' could not be read: {ex.Message}", path ?? string.Empty);
        }
    }

    private static EditorFileLoadResult ExternalFail(string code, string message, string relativePath = "", string fullPath = "") =>
        EditorFileLoadResult.Fail(code, message, relativePath, fullPath) with { IsExternal = true };
}
