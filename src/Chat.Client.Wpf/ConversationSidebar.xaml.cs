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
/// one image at a time — no bulk decode) plus the display name.</summary>
public sealed class SidebarImageItem
{
    public string FileName { get; init; } = "";
    public BitmapImage? Thumbnail { get; set; }
}

/// <summary>Row model for the Tệp section (non-image attachments).</summary>
public sealed record SidebarFileItem(string FileName);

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

    /// <summary>Guards against stale thumbnail decodes after the
    /// sidebar was repopulated for a different conversation.</summary>
    private int _populateToken;

    public ConversationSidebar(Func<long, string, Task<string?>> downloadToTempFile)
    {
        InitializeComponent();

        _downloadToTempFile = downloadToTempFile;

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
                    var item = new SidebarImageItem { FileName = fileName };
                    _images.Add(item);

                    // Lazy thumbnail decode: one attachment at a time,
                    // never blocking the UI thread, never bulk-decoding.
                    _ = DecodeThumbnailAsync(line.Id, fileName, item,
                        _populateToken);
                }
                else
                {
                    _files.Add(new SidebarFileItem(fileName));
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
