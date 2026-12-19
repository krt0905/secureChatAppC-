using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Chat.Client.Core;

namespace Chat.Client.Wpf;

/// <summary>Row model for the Ảnh section: a decoded thumbnail (lazy,
/// bounded-concurrency decode) plus the display name.
/// Round 5 issue 4: carries the attachment message id so the download
/// overlay can request an authorized token.
/// Gallery fix: the row is now an observable ViewModel with three
/// mutually exclusive visual states — loading, loaded, failed — so a
/// failed download shows a retry affordance instead of silently
/// leaving the row blank.</summary>
public sealed class SidebarImageItem : System.ComponentModel.INotifyPropertyChanged
{
    private BitmapImage? _thumbnail;
    private bool _isLoading;
    private bool _isFailed;

    public long MessageId { get; init; }

    public string FileName { get; init; } = "";

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            _thumbnail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ImageVisibility));
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            _isLoading = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LoadingVisibility));
        }
    }

    public bool IsFailed
    {
        get => _isFailed;
        private set
        {
            _isFailed = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FailedVisibility));
        }
    }

    public Visibility ImageVisibility => Thumbnail is null
        ? Visibility.Collapsed : Visibility.Visible;

    public Visibility LoadingVisibility => IsLoading
        ? Visibility.Visible : Visibility.Collapsed;

    public Visibility FailedVisibility => IsFailed
        ? Visibility.Visible : Visibility.Collapsed;

    internal void BeginLoad()
    {
        IsLoading = true;
        IsFailed = false;
    }

    internal void MarkLoaded(BitmapImage bitmap)
    {
        Thumbnail = bitmap;
        IsLoading = false;
        IsFailed = false;
    }

    internal void MarkFailed()
    {
        IsLoading = false;
        IsFailed = true;
    }

    /// <summary>Prepares the row for a user-triggered retry.</summary>
    internal void ResetForRetry() => BeginLoad();

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(
        [System.Runtime.CompilerServices.CallerMemberName]
        string? propertyName = null)
        => PropertyChanged?.Invoke(
            this,
            new System.ComponentModel.PropertyChangedEventArgs(propertyName ?? ""));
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
    // Gallery thumbnail pipeline (bounded, cached, cancellable)
    // ------------------------------------------------------------------

    /// <summary>At most this many authorized thumbnail downloads run
    /// concurrently; the rest queue. Unbounded parallel downloads made
    /// large galleries time out wholesale — every row then showed no
    /// image at all.</summary>
    private const int MaxConcurrentThumbnailDownloads = 3;

    /// <summary>Decoded thumbnails kept in memory, keyed by attachment
    /// message id. Message ids are globally unique, so the cache is
    /// safe across conversation switches. Frozen bitmaps are immutable
    /// and thread-safe; the cache is private to this process and never
    /// written to a shared location.</summary>
    private readonly Dictionary<long, BitmapImage> _thumbnailCache = new();

    /// <summary>FIFO cap on the thumbnail cache — a long conversation
    /// cannot grow memory without bound. Evicted thumbnails are simply
    /// re-downloaded (authorized) if they are needed again.</summary>
    private const int MaxCachedThumbnails = 200;

    /// <summary>Cancelled whenever the sidebar is repopulated or
    /// cleared — queued thumbnail requests for the old generation
    /// unqueue instead of piling onto the new conversation.</summary>
    private CancellationTokenSource? _populateCts;

    /// <summary>Bounded gate for the authorized download + decode
    /// pipeline.</summary>
    private readonly SemaphoreSlim _thumbnailGate =
        new(MaxConcurrentThumbnailDownloads);

    // ------------------------------------------------------------------
    // Round 5 issue 5: conversation options (Block / Delete)
    // ------------------------------------------------------------------

    /// <summary>Raised when the user clicks "Chặn người dùng" in the
    /// sidebar options section. The host relays to its existing block
    /// flow (confirmation + server call) — the sidebar never performs
    /// the action itself.</summary>
    public event EventHandler? BlockRequested;

    /// <summary>R7.3-03: raised when the user clicks "Bỏ chặn" while
    /// the other participant is blocked. The host relays to its
    /// unblock flow (confirmation + server call).</summary>
    public event EventHandler? UnblockRequested;

    /// <summary>Raised when the user clicks "Xóa cuộc trò chuyện" in
    /// the sidebar options section. The host relays to its existing
    /// delete flow (confirmation + server call).</summary>
    public event EventHandler? DeleteRequested;

    /// <summary>Gallery fix: raised when the user clicks a loaded
    /// thumbnail. The host scrolls the message list to the underlying
    /// attachment message, whose inline preview card shows the full
    /// image — click-to-preview without duplicating preview UI in the
    /// sidebar.</summary>
    public event EventHandler<long>? ImagePreviewRequested;

    /// <summary>Shows or hides the "TÙY CHỌN CUỘC TRÒ CHUYỆN" section.
    /// PRIVATE conversations: both buttons visible. GROUP conversations:
    /// the whole section is hidden — the Block action is NEVER offered
    /// for a group.</summary>
    public void ShowConversationOptions(bool isPrivate)
    {
        OptionsSection.Visibility = isPrivate
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>R7.3-03: current blocked state of the other
    /// participant (drives the Chặn/Bỏ chặn button label).</summary>
    private bool _isBlocked;

    /// <summary>R7.3-03: updates the Block button to reflect the
    /// blocked state — "Chặn người dùng" when not blocked, "Bỏ chặn"
    /// when blocked (with matching tooltip and automation name).</summary>
    public void SetBlockedState(bool isBlocked)
    {
        _isBlocked = isBlocked;

        string label = isBlocked ? "Bỏ chặn" : "Chặn người dùng";
        BlockButtonText.Text = label;
        SidebarBlockButton.ToolTip = isBlocked
            ? "Bỏ chặn người dùng này"
            : "Chặn người dùng này";
        SidebarBlockButton.SetValue(
            System.Windows.Automation.AutomationProperties.NameProperty,
            label);
    }

    /// <summary>R7.3-03: whether the other participant is currently
    /// blocked (used by the host to route Block vs Unblock).</summary>
    public bool IsBlocked => _isBlocked;

    /// <summary>Enables or disables the Block / Delete buttons while
    /// the host runs the corresponding server call (prevents double
    /// submits).</summary>
    public void SetOptionsEnabled(bool enabled)
    {
        SidebarBlockButton.IsEnabled = enabled;
        SidebarDeleteButton.IsEnabled = enabled;
    }

    private void SidebarBlockButton_Click(object sender, RoutedEventArgs e)
    {
        // R7.3-03: route to the block or unblock flow depending on
        // the current blocked state.
        if (_isBlocked)
            UnblockRequested?.Invoke(this, EventArgs.Empty);
        else
            BlockRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SidebarDeleteButton_Click(object sender, RoutedEventArgs e)
        => DeleteRequested?.Invoke(this, EventArgs.Empty);

    // ------------------------------------------------------------------
    // GROUP CHAT UI REDESIGN: "QUẢN LÝ NHÓM" section (GROUP only)
    // ------------------------------------------------------------------

    /// <summary>Raised when the user clicks "Xem thành viên". The host
    /// opens the existing "Thành viên nhóm" window.</summary>
    public event EventHandler? ViewMembersRequested;

    /// <summary>Raised when the user clicks "Đổi Admin". The host
    /// reuses the existing transfer-admin flow (successor-selection
    /// window + groups.transfer_admin).</summary>
    public event EventHandler? ChangeAdminRequested;

    /// <summary>Raised when the user clicks "Rời nhóm". The host
    /// reuses the existing leave flow (including the sole-ADMIN
    /// transfer-and-leave / dissolve dialog).</summary>
    public event EventHandler? LeaveGroupRequested;

    /// <summary>Raised when the user clicks "Xóa nhóm". The host
    /// reuses the existing delete-group flow (confirmation +
    /// groups.delete).</summary>
    public event EventHandler? DeleteGroupRequested;

    /// <summary>Shows or hides the "QUẢN LÝ NHÓM" section. GROUP
    /// conversations only — PRIVATE conversations never see this
    /// section.
    ///
    /// Role gating (stale-role fix): "Đổi Admin" and "Xóa nhóm" keep
    /// the SAME positions, labels, icons and dimensions for ADMIN and
    /// MEMBER — the role gates their IsEnabled, not their visibility.
    /// ADMIN: both enabled. MEMBER (or a role that is not yet
    /// confirmed): both visible but disabled — a disabled WPF button
    /// can be activated by neither mouse nor keyboard. The enabled
    /// state is recomputed from the confirmed role AND the
    /// connection-level enable flag (see
    /// <see cref="SetGroupManagementEnabled"/>).</summary>
    public void ShowGroupManagement(bool isGroup, bool isAdmin)
    {
        GroupManagementSection.Visibility = isGroup
            ? Visibility.Visible : Visibility.Collapsed;

        SidebarChangeAdminButton.Visibility = isGroup
            ? Visibility.Visible : Visibility.Collapsed;
        SidebarDeleteGroupButton.Visibility = isGroup
            ? Visibility.Visible : Visibility.Collapsed;

        _isAdminRole = isAdmin;
        ApplyManagementEnabledState();
    }

    /// <summary>Enables or disables the group-management buttons while
    /// the host runs the corresponding server call (prevents double
    /// submits). The admin-only actions additionally require the
    /// confirmed ADMIN role — a connection re-enable can never
    /// resurrect them for a MEMBER.</summary>
    public void SetGroupManagementEnabled(bool enabled)
    {
        _managementEnabled = enabled;
        ApplyManagementEnabledState();
    }

    /// <summary>Whether the caller's role for the current group is a
    /// CONFIRMED ADMIN (ShowGroupManagement). False for MEMBERs and
    /// for a not-yet-confirmed or failed-refresh role — the admin
    /// actions stay disabled until the role is confirmed.</summary>
    private bool _isAdminRole;

    /// <summary>Connection-level enable flag (double-submit guard).
    /// Kept separate so the role gating and the connection state
    /// compose instead of overwriting each other.</summary>
    private bool _managementEnabled = true;

    /// <summary>Recomputes IsEnabled from the composed state:
    /// Xem thành viên / Rời nhóm need only an active connection;
    /// Đổi Admin / Xóa nhóm need the connection AND the confirmed
    /// ADMIN role.</summary>
    private void ApplyManagementEnabledState()
    {
        SidebarViewMembersButton.IsEnabled = _managementEnabled;
        SidebarLeaveGroupButton.IsEnabled = _managementEnabled;

        bool adminActions = _managementEnabled && _isAdminRole;
        SidebarChangeAdminButton.IsEnabled = adminActions;
        SidebarDeleteGroupButton.IsEnabled = adminActions;
    }

    private void SidebarViewMembersButton_Click(object sender, RoutedEventArgs e)
        => ViewMembersRequested?.Invoke(this, EventArgs.Empty);

    private void SidebarChangeAdminButton_Click(object sender, RoutedEventArgs e)
        => ChangeAdminRequested?.Invoke(this, EventArgs.Empty);

    private void SidebarLeaveGroupButton_Click(object sender, RoutedEventArgs e)
        => LeaveGroupRequested?.Invoke(this, EventArgs.Empty);

    private void SidebarDeleteGroupButton_Click(object sender, RoutedEventArgs e)
        => DeleteGroupRequested?.Invoke(this, EventArgs.Empty);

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

        // Gallery fix: cancel queued thumbnail requests from the
        // previous generation. The superseded source is intentionally
        // not disposed — in-flight decodes still hold its token and
        // the sidebar lives for the whole app session.
        _populateCts?.Cancel();
        _populateCts = new CancellationTokenSource();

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

                    // Gallery fix: cached thumbnails render instantly;
                    // uncached ones go through the bounded, cancellable
                    // download + decode pipeline.
                    if (_thumbnailCache.TryGetValue(line.Id, out BitmapImage? cached))
                    {
                        item.MarkLoaded(cached);
                    }
                    else
                    {
                        item.BeginLoad();
                        _ = DecodeThumbnailAsync(item, _populateToken,
                            _populateCts?.Token ?? CancellationToken.None);
                    }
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
        _populateCts?.Cancel();
        _populateCts = new CancellationTokenSource();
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

    /// <summary>Click-to-preview on a loaded thumbnail: asks the host
    /// to reveal the underlying message (and its inline preview).</summary>
    private void ThumbnailImage_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.Image image &&
            image.DataContext is SidebarImageItem item)
        {
            ImagePreviewRequested?.Invoke(this, item.MessageId);
        }
    }

    /// <summary>Retry button in the failed-thumbnail state: re-runs
    /// the authorized download + decode for that one row.</summary>
    private void RetryThumbnail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button button &&
            button.Tag is SidebarImageItem item)
        {
            item.ResetForRetry();
            _ = DecodeThumbnailAsync(item, _populateToken,
                _populateCts?.Token ?? CancellationToken.None);
        }
    }

    /// <summary>Decodes one image thumbnail through the authorized
    /// download flow. Gallery fix: bounded concurrency (the gate),
    /// in-memory caching per message id, cancellation for obsolete
    /// populate generations, and a visible failure state with retry —
    /// a failed thumbnail is never silently blank. The token check
    /// discards results for a stale populate (the user switched
    /// conversations meanwhile).</summary>
    private async Task DecodeThumbnailAsync(
        SidebarImageItem item,
        int token,
        CancellationToken cancellationToken)
    {
        try
        {
            // Bounded concurrency: at most
            // MaxConcurrentThumbnailDownloads authorized downloads run
            // at once; the rest queue here (and unqueue immediately
            // when cancelled).
            await _thumbnailGate.WaitAsync(cancellationToken);

            try
            {
                // A queued request may have been satisfied by another
                // row of the same message while waiting.
                if (_thumbnailCache.TryGetValue(item.MessageId, out BitmapImage? cached))
                {
                    if (token == _populateToken)
                        item.MarkLoaded(cached);
                    return;
                }

                if (token != _populateToken)
                    return;

                string? tempPath = await _downloadToTempFile(
                    item.MessageId, item.FileName);

                if (tempPath is null)
                {
                    if (token == _populateToken)
                        item.MarkFailed();
                    return;
                }

                // Decode at thumbnail size — never the full image.
                var bitmap = new BitmapImage();

                bitmap.BeginInit();
                bitmap.UriSource = new Uri(tempPath, UriKind.Absolute);
                bitmap.DecodePixelWidth = 160;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                bitmap.Freeze();

                // CacheOption.OnLoad fully loaded the frozen bitmap
                // into memory — the temp file is no longer needed.
                TryDeleteTempFile(tempPath);

                // The cache is keyed by the globally-unique message id,
                // so it is valid across populate generations AND across
                // conversations: even a stale generation's download
                // warms it, so the next Populate renders instantly
                // instead of re-downloading.
                CacheThumbnail(item.MessageId, bitmap);

                if (token != _populateToken)
                    return;

                item.MarkLoaded(bitmap);
            }
            finally
            {
                _thumbnailGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Obsolete populate generation — the row was rebuilt or
            // the sidebar cleared; nothing to update.
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is NotSupportedException ||
            ex is InvalidOperationException ||
            ex is System.Net.Sockets.SocketException ||
            ex is System.IO.EndOfStreamException)
        {
            // Visible failure state with retry — never a silent blank
            // row and never a filename standing in for the image.
            if (token == _populateToken)
                item.MarkFailed();
        }
    }

    /// <summary>Stores one decoded thumbnail in the FIFO-capped
    /// in-memory cache.</summary>
    private void CacheThumbnail(long messageId, BitmapImage bitmap)
    {
        if (_thumbnailCache.ContainsKey(messageId))
            return;

        if (_thumbnailCache.Count >= MaxCachedThumbnails)
        {
            long oldestKey = _thumbnailCache.Keys.First();
            _thumbnailCache.Remove(oldestKey);
        }

        _thumbnailCache[messageId] = bitmap;
    }

    /// <summary>Best-effort temp-file cleanup after the bitmap has
    /// been fully decoded into memory.</summary>
    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (IOException)
        {
            // Best-effort cleanup; the OS temp cleaner collects it.
        }
        catch (UnauthorizedAccessException)
        {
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
