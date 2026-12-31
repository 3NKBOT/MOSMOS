using MOSMOS.Models;

namespace MOSMOS.Tests.Models;

public sealed class ImageAttachmentRulesTests
{
    private const string ValidPngBase64 = "iVBORw0KGgo=";

    [Theory]
    [InlineData("image/png")]
    [InlineData("image/jpeg")]
    [InlineData("image/webp")]
    [InlineData("image/gif")]
    [InlineData(" IMAGE/PNG ")]
    public void TryValidate_AcceptsSupportedMediaTypes(string mediaType)
    {
        var attachment = new ImageAttachment(mediaType, ValidPngBase64, "shot.png");

        Assert.True(ImageAttachmentRules.TryValidate(attachment, out var error));
        Assert.Equal(string.Empty, error);
    }

    [Fact]
    public void TryValidate_RejectsNullUnsupportedEmptyAndInvalidAttachments()
    {
        Assert.False(ImageAttachmentRules.TryValidate(null, out var nullError));
        Assert.Contains("empty", nullError, StringComparison.OrdinalIgnoreCase);

        Assert.False(ImageAttachmentRules.TryValidate(new ImageAttachment("image/bmp", ValidPngBase64), out var typeError));
        Assert.Contains("Unsupported image type", typeError, StringComparison.Ordinal);

        Assert.False(ImageAttachmentRules.TryValidate(new ImageAttachment("image/png", "  "), out var emptyError));
        Assert.Contains("no data", emptyError, StringComparison.Ordinal);

        Assert.False(ImageAttachmentRules.TryValidate(new ImageAttachment("image/png", "="), out var tinyError));
        Assert.Contains("between 1 byte", tinyError, StringComparison.Ordinal);
    }

    [Fact]
    public void TryValidate_RejectsOversizedBase64Payloads()
    {
        var overLengthLimit = new string('A', (ImageAttachmentRules.MaximumBytesPerImage * 4 / 3) + 32);
        Assert.False(ImageAttachmentRules.TryValidate(new ImageAttachment("image/png", overLengthLimit), out var lengthError));
        Assert.Contains("exceeds the 5 MB limit", lengthError, StringComparison.Ordinal);

        var justUnderLengthLimit = new string('A', ImageAttachmentRules.MaximumBytesPerImage * 4 / 3 + 14);
        Assert.False(ImageAttachmentRules.TryValidate(new ImageAttachment("image/png", justUnderLengthLimit), out var decodedError));
        Assert.Contains("between 1 byte and 5 MB", decodedError, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateMessages_AcceptsImagesOnUserMessagesWithinLimits()
    {
        var image = new ImageAttachment("image/png", ValidPngBase64, "shot.png");
        var messages = new[]
        {
            new ChatMessage(ChatRole.System, "Rules"),
            new ChatMessage(ChatRole.User, "First") { Images = [image, image, image] },
            new ChatMessage(ChatRole.Assistant, "Earlier answer"),
            new ChatMessage(ChatRole.User, "Second") { Images = [image, image] },
        };

        Assert.Null(ImageAttachmentRules.ValidateMessages(messages));
        Assert.True(ImageAttachmentRules.HasImages(messages));
        Assert.False(ImageAttachmentRules.HasImages([new ChatMessage(ChatRole.User, "No images")]));
    }

    [Fact]
    public void ValidateMessages_RejectsMoreThanFourImagesInOneMessage()
    {
        var image = new ImageAttachment("image/png", ValidPngBase64, "shot.png");
        var message = new ChatMessage(ChatRole.User, "Too many") { Images = [image, image, image, image, image] };

        var error = ImageAttachmentRules.ValidateMessages([message]);

        Assert.NotNull(error);
        Assert.Contains("at most 4 images", error!, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateMessages_RejectsMoreThanEightImagesInOneRequest()
    {
        var image = new ImageAttachment("image/png", ValidPngBase64, "shot.png");
        var messages = new[]
        {
            new ChatMessage(ChatRole.User, "One") { Images = [image, image, image] },
            new ChatMessage(ChatRole.User, "Two") { Images = [image, image, image] },
            new ChatMessage(ChatRole.User, "Three") { Images = [image, image] },
            new ChatMessage(ChatRole.User, "Four") { Images = [image] },
        };

        var error = ImageAttachmentRules.ValidateMessages(messages);

        Assert.NotNull(error);
        Assert.Contains("at most 8 images", error!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ChatRole.Assistant)]
    [InlineData(ChatRole.System)]
    [InlineData(ChatRole.Tool)]
    public void ValidateMessages_RejectsImagesOnNonUserMessages(ChatRole role)
    {
        var message = new ChatMessage(role, "Not allowed")
        {
            Images = [new ImageAttachment("image/png", ValidPngBase64)],
        };

        var error = ImageAttachmentRules.ValidateMessages([message]);

        Assert.Equal("Images can only be attached to user messages.", error);
    }

    [Fact]
    public void ValidateMessages_PropagatesPerAttachmentValidationErrors()
    {
        var tiny = new ChatMessage(ChatRole.User, "Tiny")
        {
            Images = [new ImageAttachment("image/png", "=")],
        };
        var badType = new ChatMessage(ChatRole.User, "Bad type")
        {
            Images = [new ImageAttachment("image/tiff", ValidPngBase64)],
        };

        var tinyError = ImageAttachmentRules.ValidateMessages([tiny]);
        var typeError = ImageAttachmentRules.ValidateMessages([badType]);

        Assert.NotNull(tinyError);
        Assert.Contains("between 1 byte", tinyError!, StringComparison.Ordinal);
        Assert.NotNull(typeError);
        Assert.Contains("Unsupported image type", typeError!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".png", true, "image/png")]
    [InlineData(".PNG", true, "image/png")]
    [InlineData(".jpg", true, "image/jpeg")]
    [InlineData(".jpeg", true, "image/jpeg")]
    [InlineData(".webp", true, "image/webp")]
    [InlineData(".gif", true, "image/gif")]
    [InlineData(".bmp", false, null)]
    [InlineData("", false, null)]
    public void ExtensionHelpers_MapSupportedImageExtensions(string extension, bool supported, string? expectedMediaType)
    {
        Assert.Equal(supported, ImageAttachmentRules.IsSupportedExtension(extension));
        Assert.Equal(expectedMediaType, ImageAttachmentRules.MediaTypeForExtension(extension));
    }

    [Fact]
    public void ExtensionHelpers_HandleNullExtension()
    {
        Assert.False(ImageAttachmentRules.IsSupportedExtension(null));
        Assert.Null(ImageAttachmentRules.MediaTypeForExtension(null));
    }

    [Theory]
    [InlineData("gpt-4o-mini", true)]
    [InlineData("claude-sonnet-4-5", true)]
    [InlineData("gemini-2.0-flash", true)]
    [InlineData("llava:13b", true)]
    [InlineData("llama3.2-vision:latest", true)]
    [InlineData("qwen2.5-vl:7b", true)]
    [InlineData("qwen3.5:4b", true)]
    [InlineData("llama3.2", false)]
    [InlineData("custom-model", false)]
    [InlineData("text-embedding-3-large", false)]
    [InlineData("whisper-1", false)]
    [InlineData("  ", false)]
    public void ModelVisionHeuristics_DetectsCommonVisionModelNames(string modelId, bool expected)
    {
        Assert.Equal(expected, ModelVisionHeuristics.IsLikelyVisionModel(modelId));
    }
}
