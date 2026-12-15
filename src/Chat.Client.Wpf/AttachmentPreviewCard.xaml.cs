using System;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace Chat.Client.Wpf;

/// <summary>
/// Post-M6 round 2 (feature 4): inline preview for one attachment
/// message. The card is created with the message id and the original
/// file name; the owning window calls <see cref="LoadPreviewAsync"/>
/// with a delegate that downloads the authorized content to a local
/// file (image thumbnails decode in memory; video/audio need a
/// seekable local file for MediaElement).
///
/// Safety: the file name is display metadata only — it is never used
/// to build a server path. Temp files live in the user's temp folder
/// and are deleted when the card unloads.
/// </summary>
public partial class AttachmentPreviewCard : UserControl
{
    /// <summary>Preview kinds derived from the file extension.</summary>
    public enum PreviewKind { Image, Video, Audio, File }

    private readonly long _messageId;
    private readonly PreviewKind _kind;
    private readonly Func<long, string, Task<string?>> _downloadToTempFile;
    private string? _tempFilePath;
    private bool _mediaLoaded;
    private bool _previewLoaded;
    private bool _disposed;

    /// <summary>Maps an extension to a preview kind (mirrors the
    /// server-side AttachmentTypePolicy media groups).</summary>
    public static PreviewKind KindOf(string fileName)
    {
        string ext = Path.GetExtension(fileName)?.ToLowerInvariant() ?? "";

        return ext switch
        {
            ".jpg" or ".jpeg" or ".png" or ".webp" => PreviewKind.Image,
            ".mp4" => PreviewKind.Video,
            ".mp3" or ".wav" => PreviewKind.Audio,
            _ => PreviewKind.File,
        };
    }

    /// <param name="messageId">Attachment message id used by the
    /// download delegate to request an authorized token.</param>
    /// <param name="fileName">Original file name (display only).</param>
    /// <param name="downloadToTempFile">Async delegate: (messageId,
    /// suggestedName) → local temp file path, or null on failure. The
    /// delegate owns token acquisition and stream copy.</param>
    public AttachmentPreviewCard(
        long messageId,
        string fileName,
        Func<long, string, Task<string?>> downloadToTempFile)
    {
        InitializeComponent();

        _messageId = messageId;
        _kind = KindOf(fileName);
        _downloadToTempFile = downloadToTempFile;

        FileNameText.Text = fileName;
        Unloaded += (_, _) => CleanupTempFile();

        // Auto-load the preview once the card enters the visual tree.
        // The _previewLoaded flag prevents re-downloads if list
        // virtualization unloads and reloads the card.
        Loaded += (_, _) => LoadPreviewAsync();

        switch (_kind)
        {
            case PreviewKind.Image:
                KindIcon.Text = "🖼️";
                HintText.Text = "Đang tải bản xem trước…";
                break;
            case PreviewKind.Video:
                KindIcon.Text = "🎬";
                MediaHintText.Text = "Video";
                HintText.Text = "Đang tải bản xem trước…";
                break;
            case PreviewKind.Audio:
                KindIcon.Text = "🎵";
                MediaHintText.Text = "Audio";
                HintText.Text = "Đang tải bản xem trước…";
                break;
            default:
                KindIcon.Text = "📎";
                HintText.Text = "Nhấp đúp vào tin nhắn để tải tệp.";
                break;
        }
    }

    /// <summary>Downloads the attachment and renders the preview.
    /// Never blocks the UI thread; failures degrade to the plain
    /// file-card look.</summary>
    public async void LoadPreviewAsync()
    {
        if (_kind == PreviewKind.File || _disposed || _previewLoaded)
            return;

        _previewLoaded = true;

        try
        {
            string? path = await _downloadToTempFile(_messageId, FileNameText.Text);

            if (_disposed || path is null)
            {
                HintText.Text = "Không tải được bản xem trước. Nhấp đúp để tải tệp.";
                return;
            }

            _tempFilePath = path;

            switch (_kind)
            {
                case PreviewKind.Image:
                    RenderImage(path);
                    break;
                case PreviewKind.Video:
                case PreviewKind.Audio:
                    PrepareMedia(path);
                    break;
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            if (!_disposed)
                HintText.Text = "Không tải được bản xem trước. Nhấp đúp để tải tệp.";
        }
    }

    private void RenderImage(string path)
    {
        // Decode at a bounded size so a 4000×3000 photo does not
        // allocate a full-size bitmap in the list.
        var decoder = BitmapDecoder.Create(
            new Uri(path),
            BitmapCreateOptions.None,
            BitmapCacheOption.OnLoad);

        int decodeWidth = Math.Min(320, decoder.Frames[0].PixelWidth);

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri(path);
        bitmap.DecodePixelWidth = decodeWidth;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.EndInit();
        bitmap.Freeze();

        ThumbnailImage.Source = bitmap;
        ThumbnailImage.Visibility = Visibility.Visible;
        HintText.Text = "";
    }

    private void PrepareMedia(string path)
    {
        // MediaElement requires a seekable local stream; the temp file
        // provides one. LoadedBehavior=Manual → no autoplay.
        MediaElement.Source = new Uri(path);
        _mediaLoaded = true;
        HintText.Text = "";
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded)
            return;

        if (MediaElement.CanPause &&
            MediaElement.Position < MediaElement.NaturalDuration &&
            MediaElement.Clock is null &&
            IsPlaying())
        {
            MediaElement.Pause();
            PlayPauseButton.Content = "▶ Phát";
        }
        else
        {
            MediaElement.Play();
            PlayPauseButton.Content = "⏸ Tạm dừng";
        }
    }

    private bool IsPlaying()
    {
        // MediaElement has no IsPlaying property; approximate via the
        // clock-less manual mode and a non-zero position with a live
        // duration. Simplest robust check: try Pause semantics via
        // position tracking is overkill — use the button state.
        return PlayPauseButton.Content is string s && s.StartsWith("⏸");
    }

    private void MediaElement_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        // Codec missing / unsupported container → graceful fallback.
        MediaPanel.Visibility = Visibility.Collapsed;
        HintText.Text = "Không phát được tệp này (thiếu bộ giải mã?). " +
            "Nhấp đúp để tải về.";
        PlayPauseButton.Content = "▶ Phát";
    }

    private void MediaElement_MediaEnded(object? sender, RoutedEventArgs e)
    {
        PlayPauseButton.Content = "▶ Phát";
        MediaElement.Position = TimeSpan.Zero;
    }

    private void CleanupTempFile()
    {
        if (_disposed)
            return;

        _disposed = true;

        try
        {
            if (_mediaLoaded)
            {
                MediaElement.Close();
                _mediaLoaded = false;
            }

            if (_tempFilePath is not null &&
                File.Exists(_tempFilePath))
            {
                File.Delete(_tempFilePath);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup; the OS temp cleaner will collect it.
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
