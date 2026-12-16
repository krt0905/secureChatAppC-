using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Chat.Client.Core;

namespace Chat.Client.Wpf;

/// <summary>Row model for the Ảnh section: a decoded thumbnail (lazy,
/// one image at a time — no bulk decode) plus the display name.
/// Round 5 issue 4: carries the attachment message id so the download
/// overlay can request an authorized token.</summary>
public sealed class SidebarImageItem
{
    public long MessageId { get; init; }

    public string FileName { get; init; } = "";

    public BitmapImage? Thumbnail { get; set; }
}

/// <summary>Row model for the Tệp section (non-image attachments).
/// Round 5 issue 4: carries the attachment message id and the file
/// size for the download button and size display.</summary>
public sealed class SidebarFileItem
{
    public SidebarFileItem(long messageId, string fileName, long? sizeBytes)
    {
        MessageId = messageId;
        FileName = fileName;
        SizeBytes = sizeBytes;
    }

    public long MessageId { get; }

    public string FileName { get; }

    public long? SizeBytes { get; }

    public string SizeText => SizeBytes is long s ? FormatSize(s) : "";

    public Visibility SizeVisibility => SizeBytes.HasValue
        ? Visibility.Visible : Visibility.Collapsed;

    internal static string FormatSize(long bytes)
    {
        if (bytes >= 1024 * 1024)
            return $"{(bytes / (1024.0 * 1024.0)):0.#} MB";
        if (bytes >= 1024)
            return $"{(bytes / 1024.0):0.#} KB";
        return $"{bytes} B";
    }
}

/// <summary>Row model for the Liên kết section (URLs extracted from
/// TEXT messages). Only http/https URLs are ever accepted.</summary>
public sealed record SidebarLinkItem(string Url, string Sender, string SentAtText)
{
    public string DetailLine => $"{Sender} · {SentAtText}";
}

/// <summary>
/// Round 4 feature D: the collapsible right sidebar of the
/// conversation workspace (Ảnh / Tệp / Liên kết). The host
/// (ConversationView) populates it from the ALREADY-loaded
/// conversation lines — no extra history fetches, no new server
/// endpoints, no link-index migration. Image thumbnails decode
/// lazily, one attachment at a time, through the authorized download
/// token flow.
/// </summary>
public partial class ConversationSidebar : UserControl
{
    private static readonly string[] ImageExtensions =
        { ".jpg", ".jpeg", ".png", ".webp" };

    private readonly ObservableCollection<SidebarImageItem> _images = new();
    private readonly ObservableCollection<SidebarFileItem> _files = new();
    private readonly ObservableCollection<SidebarLinkItem> _links = new();

    /// <summary>Downloader provided by the host (authorized token
    /// flow → temp file path, or null on failure).</summary>
    private readonly Func<long, string, Task<string?>> _downloadToTempFile;

    /// <summary>Round 5 issue 4: authorized SAVE downloader provided
    /// by the host (token → SaveFileDialog → TLS stream → file).
    /// Raised by the file-row and image-overlay download buttons.</summary>
    private readonly Func<long, string, Task> _downloadToDisk;

    /// <summary>Guards against stale thumbnail decodes after the
    /// sidebar was repopulated for a different conversation.</summary>
    private int _populateToken;

    // ------------------------------------------------------------------
    // Round 5 issue 5: conversation options (Block / Delete)
    // ------------------------------------------------------------------

    /// <summary>Raised when the user clicks "Chặn người dùng" in the
    /// sidebar options section. The host relays to its existing block
    /// flow (confirmation + server call) — the sidebar never performs
    /// the action itself.</summary>
    public event EventHandler? BlockRequested;

    /// <summary>Raised when the user clicks "Xóa cuộc trò chuyện" in
    /// the sidebar options section. The host relays to its existing
    /// delete flow (confirmation + server call).</summary>
    public event EventHandler? DeleteRequested;

    /// <summary>Shows or hides the "TÙY CHỌN CUỘC TRÒ CHUYỆN" section.
    /// PRIVATE conversations: both buttons visible. GROUP conversations:
    /// the whole section is hidden — the Block action is NEVER offered
    /// for a group.</summary>
    public void ShowConversationOptions(bool isPrivate)
    {
        OptionsSection.Visibility = isPrivate
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Enables or disables the Block / Delete buttons while
    /// the host runs the corresponding server call (prevents double
    /// submits).</summary>
    public void SetOptionsEnabled(bool enabled)
    {
        SidebarBlockButton.IsEnabled = enabled;
        SidebarDeleteButton.IsEnabled = enabled;
    }

    private void SidebarBlockButton_Click(object sender, RoutedEventArgs e)
        => BlockRequested?.Invoke(this, EventArgs.Empty);

    private void SidebarDeleteButton_Click(object sender, RoutedEventArgs e)
        => DeleteRequested?.Invoke(this, EventArgs.Empty);

    public ConversationSidebar(
        Func<long, string, Task<string?>> downloadToTempFile,
        Func<long, string, Task> downloadToDisk)
    {
        InitializeComponent();

        _downloadToTempFile = downloadToTempFile;
        _downloadToDisk = downloadToDisk;

        ImagesList.ItemsSource = _images;
        FilesList.ItemsSource = _files;
        LinksList.ItemsSource = _links;
    }

    /// <summary>
    /// Rebuilds all three sections from the given conversation lines.
    /// Called by the host on every Configure (clearing stale data) and
    /// after each history/live merge.
    /// </summary>
    /// <param name="lines">The conversation's rendered lines, oldest
    /// first (order is preserved within each section).</param>
    public void Populate(
        IReadOnlyList<ConversationView.ConversationLine> lines)
    {
        _populateToken++;

        _images.Clear();
        _files.Clear();
        _links.Clear();

        foreach (ConversationView.ConversationLine line in lines)
        {
            if (line.IsAttachment)
            {
                string fileName = line.Text.StartsWith("📎")
                    ? line.Text[1..].Trim()
                    : line.Text.Trim();

                string extension = Path.GetExtension(fileName)?.ToLowerInvariant() ?? "";

                if (ImageExtensions.Contains(extension))
                {
                    var item = new SidebarImageItem
                    {
                        MessageId = line.Id,
                        FileName = fileName
                    };
                    _images.Add(item);

                    // Lazy thumbnail decode: one attachment at a time,
                    // never blocking the UI thread, never bulk-decoding.
                    _ = DecodeThumbnailAsync(line.Id, fileName, item,
                        _populateToken);
                }
                else
                {
                    _files.Add(new SidebarFileItem(line.Id, fileName, null));
                }
            }
            else
            {
                // Links come from TEXT messages only. Only http/https
                // URLs are accepted — javascript:, file: and every
                // other scheme is rejected (never auto-opened; the
                // user copies/opens them manually after confirming).
                foreach (string url in ExtractUrls(line.Text))
                {
                    _links.Add(new SidebarLinkItem(
                        url,
                        line.HeaderText,
                        string.Empty));
                }
            }
        }

        UpdateEmptyStates();
    }

    /// <summary>Clears all sections (used when the workspace switches
    /// to a conversation with no data or to the empty state).</summary>
    public void Clear()
    {
        _populateToken++;
        _images.Clear();
        _files.Clear();
        _links.Clear();
        UpdateEmptyStates();

        // Round 5 issue 5: never leave stale Block/Delete options on
        // screen when the workspace switches to the empty state.
        OptionsSection.Visibility = Visibility.Collapsed;
    }

    private void UpdateEmptyStates()
    {
        ImagesEmptyText.Visibility =
            _images.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FilesEmptyText.Visibility =
            _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LinksEmptyText.Visibility =
            _links.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------
    // Round 5 issue 4: authorized download actions
    // ------------------------------------------------------------------

    /// <summary>File-row download icon: resolves the attachment
    /// message id and runs the host's authorized save flow (token →
    /// SaveFileDialog → TLS stream). Server storage paths are never
    /// exposed; authorization is never bypassed.</summary>
    private async void FileDownloadButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button button &&
            button.Tag is SidebarFileItem file)
        {
            await _downloadToDisk(file.MessageId, file.FileName);
        }
    }

    /// <summary>Image-overlay download icon (top-right corner of the
    /// thumbnail): same authorized save flow.</summary>
    private async void ImageDownloadButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button button &&
            button.Tag is SidebarImageItem image)
        {
            await _downloadToDisk(image.MessageId, image.FileName);
        }
    }

    /// <summary>Decodes one image thumbnail through the authorized
    /// download flow. The token check discards results for a stale
    /// populate (the user switched conversations meanwhile).</summary>
    private async Task DecodeThumbnailAsync(
        long messageId,
        string fileName,
        SidebarImageItem item,
        int token)
    {
        try
        {
            string? tempPath = await _downloadToTempFile(messageId, fileName);

            if (tempPath is null || token != _populateToken)
                return;

            // Decode at thumbnail size — never the full image.
            var bitmap = new BitmapImage();

            bitmap.BeginInit();
            bitmap.UriSource = new Uri(tempPath, UriKind.Absolute);
            bitmap.DecodePixelWidth = 160;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();

            if (token != _populateToken)
                return;

            item.Thumbnail = bitmap;

            int index = _images.IndexOf(item);

            if (index >= 0)
            {
                // Re-set the row so the binding refreshes.
                _images[index] = item;
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is NotSupportedException ||
            ex is InvalidOperationException ||
            ex is System.Net.Sockets.SocketException ||
            ex is System.IO.EndOfStreamException)
        {
            // A failed thumbnail leaves the row without an image —
            // never breaks the sidebar.
        }
    }

    /// <summary>
    /// Extracts http/https URLs from a TEXT message. Only URLs with
    /// the http or https scheme are accepted; javascript:, file:,
    /// data: and every other scheme is rejected. The extraction is
    /// deliberately conservative: a token must start with
    /// "http://" or "https://" and run until the first whitespace.
    /// Trailing punctuation (.,;!?)]}>"') is stripped.
    /// </summary>
    internal static IEnumerable<string> ExtractUrls(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            yield break;

        foreach (string rawToken in text.Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string token = rawToken.Trim();

            bool http = token.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
            bool https = token.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (!http && !https)
                continue;

            // Strip trailing punctuation that is almost never part of
            // the URL.
            token = token.TrimEnd('.', ',', ';', '!', '?', ')', ']', '}', '"', '\'');

            // A scheme alone is not a URL.
            if (token.Length <= (https ? 8 : 7))
                continue;

            yield return token;
        }
    }
}
