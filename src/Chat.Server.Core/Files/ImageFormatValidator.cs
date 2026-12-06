namespace Chat.Server.Core.Files;

/// <summary>
/// Result of sniffing an uploaded image's actual content.
/// </summary>
public enum ImageFormatCheckResult
{
    /// <summary>Content matches one of the allowed formats.</summary>
    Ok,

    /// <summary>Content is empty or shorter than any magic number.</summary>
    Empty,

    /// <summary>Content does not match any allowed format.</summary>
    Unsupported,

    /// <summary>Content exceeds the maximum allowed size.</summary>
    TooLarge,
}

/// <summary>
/// Content-type constants for the allowed avatar image formats.
/// </summary>
public static class AvatarContentTypes
{
    public const string Jpeg = "image/jpeg";
    public const string Png = "image/png";
    public const string Webp = "image/webp";
}

/// <summary>
/// Validates the ACTUAL content of an uploaded avatar image by magic
/// bytes, not by file extension or client-declared content type
/// (M3-T4 requirement: "Validate ... actual file format").
///
/// Allowed formats (P0 USER-03): JPEG, PNG, WebP.
/// Magic numbers:
/// - JPEG: FF D8 FF
/// - PNG:  89 50 4E 47 0D 0A 1A 0A
/// - WebP: "RIFF" .... "WEBP" (bytes 0-3 and 8-11)
/// </summary>
public static class ImageFormatValidator
{
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] PngMagic =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] RiffMagic =
        [0x52, 0x49, 0x46, 0x46]; // "RIFF"
    private static readonly byte[] WebpMagic =
        [0x57, 0x45, 0x42, 0x50]; // "WEBP"

    /// <summary>
    /// Sniffs the content and returns the detected content type, or
    /// null when the content is not one of the allowed formats.
    /// </summary>
    public static string? DetectContentType(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith(JpegMagic))
            return AvatarContentTypes.Jpeg;

        if (content.StartsWith(PngMagic))
            return AvatarContentTypes.Png;

        if (content.Length >= 12 &&
            content.StartsWith(RiffMagic) &&
            content.Slice(8, 4).SequenceEqual(WebpMagic))
        {
            return AvatarContentTypes.Webp;
        }

        return null;
    }

    /// <summary>
    /// Full validation: size limit first (cheap), then magic bytes.
    /// </summary>
    public static (ImageFormatCheckResult Result, string? ContentType)
        Validate(byte[] content, long maxBytes)
    {
        if (content.Length == 0)
            return (ImageFormatCheckResult.Empty, null);

        if (content.LongLength > maxBytes)
            return (ImageFormatCheckResult.TooLarge, null);

        string? contentType = DetectContentType(content);

        return contentType is null
            ? (ImageFormatCheckResult.Unsupported, null)
            : (ImageFormatCheckResult.Ok, contentType);
    }

    /// <summary>
    /// Canonical file extension for a validated content type. Used to
    /// build the server-side storage file name; never derived from the
    /// client-supplied file name.
    /// </summary>
    public static string ExtensionFor(string contentType) =>
        contentType switch
        {
            AvatarContentTypes.Jpeg => ".jpg",
            AvatarContentTypes.Png => ".png",
            AvatarContentTypes.Webp => ".webp",
            _ => throw new ArgumentException(
                "Unsupported content type.", nameof(contentType))
        };
}
