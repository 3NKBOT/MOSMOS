using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MOSMOS.Models;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>One image shown inside chat (a user attachment or a tool screenshot), clickable to enlarge.</summary>
public sealed class ChatImageViewModel
{
    private const int ThumbnailWidth = 360;
    private const int FullWidth = 1800;

    private ChatImageViewModel(string caption, string tooltipPath, string mediaType, ImageSource? thumbnail, ImageSource? fullImage)
    {
        Caption = caption;
        TooltipPath = tooltipPath;
        MediaType = mediaType;
        Thumbnail = thumbnail;
        FullImage = fullImage;
    }

    public string Caption { get; }

    public string TooltipPath { get; }

    public string MediaType { get; }

    public ImageSource? Thumbnail { get; }

    public ImageSource? FullImage { get; }

    public string MediaTypeLabel => MediaType switch
    {
        "image/png" => "PNG",
        "image/jpeg" => "JPEG",
        "image/webp" => "WEBP",
        "image/gif" => "GIF",
        _ => MediaType,
    };

    public string Tooltip => $"{TooltipPath} · {MediaTypeLabel} · click to enlarge";

    public string OpenAutomationName => $"Enlarge image {Caption}";

    public static ChatImageViewModel? TryCreate(ImageAttachment? attachment, string? fullPath = null)
    {
        if (attachment is null)
        {
            return null;
        }

        var caption = string.IsNullOrWhiteSpace(attachment.Name) ? "Image" : attachment.Name.Trim();
        var base64 = attachment.Base64Data?.Trim() ?? string.Empty;
        var thumbnail = Decode(base64, ThumbnailWidth);
        var full = Decode(base64, FullWidth);
        var tooltipPath = string.IsNullOrWhiteSpace(fullPath) ? caption : fullPath.Trim();
        return new ChatImageViewModel(caption, tooltipPath, attachment.MediaType ?? string.Empty, thumbnail, full);
    }

    private static ImageSource? Decode(string base64, int decodeWidth)
    {
        if (base64.Length == 0)
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(base64);
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = decodeWidth;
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
