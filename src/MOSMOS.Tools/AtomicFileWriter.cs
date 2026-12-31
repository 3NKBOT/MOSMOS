namespace MOSMOS.Tools;

/// <summary>
/// Writes a temporary file in the target directory, flushes it to disk and moves it over the destination so a crash
/// or failure never leaves a half-written workspace file.
/// </summary>
internal static class AtomicFileWriter
{
    public static void WriteAllBytes(string targetPath, byte[] bytes, bool overwrite)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new IOException($"Cannot determine the parent directory of '{targetPath}'.");
        }

        var temporaryPath = Path.Combine(directory, ".mosmos-tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, targetPath, overwrite);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup of the temporary file; the destination was never partially written.
                }
            }
        }
    }
}
