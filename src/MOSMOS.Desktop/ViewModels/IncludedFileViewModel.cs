using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MOSMOS.Models;
using MOSMOS.Tools.Editing;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>One file the user explicitly attached to the composer for the next message.</summary>
public sealed class IncludedFileViewModel
{
    public IncludedFileViewModel(EditorFileLoadResult load)
    {
        RelativePath = load.RelativePath;
        FullPath = load.FullPath;
        Content = load.Content;
        SizeBytes = load.SizeBytes;
        EncodingName = load.EncodingName;
        IsExternal = load.IsExternal;
    }

    public string RelativePath { get; }

    public string FullPath { get; }

    public string Content { get; }

    public long SizeBytes { get; }

    public string EncodingName { get; }

    public bool IsExternal { get; }

    public string DisplayName
    {
        get
        {
            if (!IsExternal)
            {
                return RelativePath;
            }

            var name = Path.GetFileName(FullPath);
            return string.IsNullOrEmpty(name) ? FullPath : name;
        }
    }

    public string SizeLabel => FormatSize(SizeBytes);

    public string Tooltip => IsExternal
        ? $"{FullPath} · outside the active workspace (read-only) · {SizeLabel} · {EncodingName} · snapshot read when attached"
        : $"{RelativePath} · {SizeLabel} · {EncodingName} · snapshot read when attached";

    public string RemoveAutomationName => $"Remove included file {DisplayName}";

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1_048_576 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes / 1_048_576d:0.##} MB",
    };
}

/// <summary>One image the user attached to the composer for the next message.</summary>
public sealed class IncludedImageViewModel
{
    public IncludedImageViewModel(WorkspaceImageLoadResult load)
    {
        RelativePath = load.RelativePath;
        FullPath = load.FullPath;
        Attachment = load.Image ?? throw new ArgumentException("A successful image load must include an attachment.", nameof(load));
        SizeBytes = load.SizeBytes;
        IsExternal = load.IsExternal;
        Thumbnail = CreateThumbnail(Attachment);
    }

    public string RelativePath { get; }

    public string FullPath { get; }

    public ImageAttachment Attachment { get; }

    public ImageSource? Thumbnail { get; }

    public long SizeBytes { get; }

    public bool IsExternal { get; }

    public string DisplayName
    {
        get
        {
            if (!IsExternal)
            {
                return RelativePath;
            }

            var name = Path.GetFileName(FullPath);
            return string.IsNullOrEmpty(name) ? FullPath : name;
        }
    }

    public string MediaTypeLabel => Attachment.MediaType switch
    {
        "image/png" => "PNG",
        "image/jpeg" => "JPEG",
        "image/webp" => "WEBP",
        "image/gif" => "GIF",
        _ => Attachment.MediaType,
    };

    public string SizeLabel => IncludedFileViewModel.FormatSize(SizeBytes);

    public string Tooltip => IsExternal
        ? $"{FullPath} · outside the active workspace · {MediaTypeLabel} · {SizeLabel} · sent with the next message"
        : $"{RelativePath} · {MediaTypeLabel} · {SizeLabel} · sent with the next message";

    public string RemoveAutomationName => $"Remove included image {DisplayName}";

    private static ImageSource? CreateThumbnail(ImageAttachment attachment)
    {
        try
        {
            var bytes = Convert.FromBase64String(attachment.Base64Data);
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 180;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }
}
