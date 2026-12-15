namespace Chat.Server.Core.Files;

/// <summary>
/// Centralized attachment file-type policy (M6-T2a, P0 MEDIA-01/02).
///
/// Approved P0 extension allowlist (DECISION_OVERRIDES, M6-T2a):
/// - Images:    .jpg .jpeg .png .webp
/// - Documents: .pdf .txt .docx .xlsx .pptx
/// - Media (post-M6 round 2): .mp4 .mp3 .wav
///
/// IMPORTANT — this allowlist is NOT malware detection and is NOT
/// proof that a file is safe. It only limits which file kinds may be
/// stored. Stored documents are never executed, rendered or parsed by
/// the server; the client is responsible for safe handling.
///
/// The client-supplied Content-Type is never trusted: for images the
/// canonical content type is derived from magic bytes via
/// <see cref="ImageFormatValidator.DetectContentType"/>; for documents
/// it is derived from the extension map below.
/// </summary>
public static class AttachmentTypePolicy
{
    /// <summary>Maximum attachment size: 100 MiB (MEDIA-08, NFR-PERF-06).</summary>
    public const long MaxAttachmentBytes = 104857600;

    /// <summary>Approved P0 extensions (lowercase, with leading dot).</summary>
    public static readonly IReadOnlyList<string> AllowedExtensions =
    [
        ".jpg", ".jpeg", ".png", ".webp",
        ".pdf", ".txt", ".docx", ".xlsx", ".pptx",
        ".mp4", ".mp3", ".wav",
    ];

    /// <summary>
    /// Canonical content types for document extensions. Image content
    /// types come from <see cref="ImageFormatValidator"/> magic-byte
    /// sniffing instead.
    /// </summary>
    private static readonly Dictionary<string, string> DocumentContentTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".txt"] = "text/plain",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            [".mp4"] = "video/mp4",
            [".mp3"] = "audio/mpeg",
            [".wav"] = "audio/wav",
        };

    /// <summary>
    /// Returns the lowercase extension of <paramref name="originalFileName"/>
    /// (with leading dot), or an empty string when the name has none.
    /// The filename is metadata only — the result is used solely for
    /// the type-policy decision, never for a filesystem path.
    /// </summary>
    public static string GetExtension(string originalFileName)
    {
        if (string.IsNullOrWhiteSpace(originalFileName))
            return string.Empty;

        string name = originalFileName.Trim();
        int dot = name.LastIndexOf('.');
        return dot < 0 || dot == name.Length - 1
            ? string.Empty
            : name[dot..].ToLowerInvariant();
    }

    /// <summary>
    /// True when the extension is on the approved allowlist
    /// (case-insensitive).
    /// </summary>
    public static bool IsAllowed(string extension) =>
        extension.Length > 0 &&
        AllowedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Canonical storage extension for an allowed extension: ".jpeg"
    /// is normalized to ".jpg"; everything else is returned lowercase
    /// as-is.
    /// </summary>
    public static string NormalizeExtension(string extension) =>
        extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            ? ".jpg"
            : extension.ToLowerInvariant();

    /// <summary>
    /// Derives the canonical content type server-side. For image
    /// extensions the caller must supply the magic-byte-detected type
    /// (see <see cref="ImageFormatValidator.DetectContentType"/>);
    /// document types are derived from the extension map.
    /// Returns null when the extension is unknown.
    /// </summary>
    public static string? GetContentType(string extension, string? detectedImageContentType) =>
        extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => detectedImageContentType ?? AvatarContentTypes.Jpeg,
            ".png" => detectedImageContentType ?? AvatarContentTypes.Png,
            ".webp" => detectedImageContentType ?? AvatarContentTypes.Webp,
            _ => DocumentContentTypes.TryGetValue(extension, out string? type)
                ? type
                : null,
        };

    /// <summary>
    /// True when the extension belongs to an image kind whose actual
    /// content must be verified by magic bytes before storage.
    /// </summary>
    public static bool RequiresImageMagicByteCheck(string extension) =>
        extension is ".jpg" or ".jpeg" or ".png" or ".webp";
}
