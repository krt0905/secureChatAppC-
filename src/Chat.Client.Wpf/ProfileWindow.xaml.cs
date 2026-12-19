using System;
using System.IO;
using System.Linq;
using System.Media;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M3-T3/M3-T4 profile dialog (SRS USER-01/USER-02/USER-03). Shows the
/// immutable username, lets the owner edit the display name, and
/// (M3-T4) displays the avatar with upload/remove for the owner.
/// When opened for another user the editors are disabled (server-side
/// authorization would reject the change anyway; the UI mirrors that).
///
/// Avatar bytes never travel through the JSON chat channel: upload and
/// download go over the dedicated file-transfer TLS connection using a
/// single-use token requested on the main connection.
/// </summary>
public partial class ProfileWindow : Window
{
    /// <summary>Maximum avatar size accepted client-side (5 MB).</summary>
    private const long MaxAvatarBytes = 5 * 1024 * 1024;

    private static readonly string[] AllowedExtensions =
        [".jpg", ".jpeg", ".png", ".webp"];

    private readonly IChatTransport _connection;
    private readonly bool _isOwnProfile;

    /// <summary>The target account's login username. INTERNAL ONLY:
    /// it drives the profile/avatar server calls and is never shown
    /// when viewing ANOTHER user (R7.2-02). Own profile keeps the
    /// immutable-username display (existing approved behavior).</summary>
    private readonly string _username;

    public ProfileWindow(
        IChatTransport connection,
        string username,
        bool isOwnProfile)
    {
        InitializeComponent();

        _connection = connection;
        _isOwnProfile = isOwnProfile;
        _username = username;

        // R7.2-02: the username field is visible ONLY on the owner's
        // own profile. For other users it is collapsed entirely — the
        // username is never rendered, never in a tooltip and never in
        // an accessibility label.
        UsernameBox.Text = username;
        UsernameBox.Visibility = isOwnProfile
            ? Visibility.Visible : Visibility.Collapsed;
        UsernameLabel.Visibility = isOwnProfile
            ? Visibility.Visible : Visibility.Collapsed;

        // R7.2-02: the window title shows the DISPLAY NAME for other
        // users (filled after LoadAsync resolves it); the username is
        // never used as a visible title.
        TitleText.Text = isOwnProfile
            ? "Hồ sơ của tôi"
            : "Hồ sơ người dùng";

        if (!isOwnProfile)
        {
            DisplayNameBox.IsEnabled = false;
            SaveButton.Visibility = Visibility.Collapsed;
            UploadAvatarButton.Visibility = Visibility.Collapsed;
            RemoveAvatarButton.Visibility = Visibility.Collapsed;
            EditBiologyButton.Visibility = Visibility.Collapsed;
        }

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);
    }

    /// <summary>
    /// Loads the profile (and avatar) from the server and fills the
    /// fields. Returns false when the profile could not be loaded.
    /// </summary>
    public async Task<bool> LoadAsync()
    {
        SaveButton.IsEnabled = false;

        try
        {
            Contracts.UsersProfileResult result =
                await _connection.GetProfileAsync(_username);

            if (!result.Success)
            {
                StatusText.Text = result.Message;
                return false;
            }

            DisplayNameBox.Text = result.DisplayName ?? "";

            // Biology summary: the server only fills these fields when
            // the viewer is authorized (owner, or accepted friend with
            // sharing on). Missing values show the neutral placeholder.
            BirthDateValue.Text = string.IsNullOrWhiteSpace(result.BirthDate)
                ? "Chưa có dữ liệu"
                : result.BirthDate.Trim();
            GenderValue.Text = string.IsNullOrWhiteSpace(result.Gender)
                ? "Chưa có dữ liệu"
                : result.Gender.Trim();
            AddressValue.Text = string.IsNullOrWhiteSpace(result.Address)
                ? "Chưa có dữ liệu"
                : result.Address.Trim();
            PhoneValue.Text = string.IsNullOrWhiteSpace(result.PhoneNumber)
                ? "Chưa có dữ liệu"
                : result.PhoneNumber.Trim();

            // R7.2-02: for ANOTHER user the title uses the DISPLAY
            // NAME (never the username). Empty display names fall
            // back to a neutral label — the username is never shown
            // as a fallback.
            if (!_isOwnProfile)
            {
                TitleText.Text = string.IsNullOrWhiteSpace(result.DisplayName)
                    ? "Hồ sơ người dùng"
                    : $"Hồ sơ: {result.DisplayName.Trim()}";
            }

            await LoadAvatarAsync();
            return true;
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không tải được hồ sơ. Vui lòng thử lại.";
            return false;
        }
        finally
        {
            SaveButton.IsEnabled = _isOwnProfile && _connection.IsConnected;
        }
    }

    /// <summary>
    /// Downloads the avatar bytes over the file-transfer connection
    /// and displays them. A missing avatar simply leaves the
    /// placeholder; a failed download shows a non-fatal status.
    /// </summary>
    private async Task LoadAvatarAsync()
    {
        try
        {
            var token = await _connection.RequestAvatarDownloadTokenAsync(
                _username);

            if (!token.Success || token.TransferToken is null)
                return; // No avatar (or unavailable): keep placeholder.

            var downloaded = await _connection.DownloadAvatarAsync(
                token.TransferToken,
                token.Host,
                token.Port ?? FileTransferLimits.DefaultTransferPort);

            if (downloaded is not null)
                ShowAvatar(downloaded.Value.Content);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException ||
            ex is System.Net.Sockets.SocketException)
        {
            // Avatar is optional: never block the profile dialog.
            StatusText.Text = "Không tải được ảnh đại diện.";
        }
    }

    private void ShowAvatar(byte[] content)
    {
        try
        {
            var image = new BitmapImage();

            using var stream = new MemoryStream(content);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();

            AvatarImage.Source = image;
        }
        catch (NotSupportedException)
        {
            // Corrupt/unsupported image: keep the placeholder.
        }
    }

    private async void UploadAvatarButton_Click(
        object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn ảnh đại diện",
            Filter = "Ảnh (JPEG, PNG, WebP)|*.jpg;*.jpeg;*.png;*.webp|Tất cả tệp|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        byte[] content;

        try
        {
            content = await File.ReadAllBytesAsync(dialog.FileName);
        }
        catch (IOException)
        {
            StatusText.Text = "Không đọc được tệp đã chọn.";
            return;
        }

        // Client-side pre-checks (server re-validates everything).
        if (content.Length == 0)
        {
            StatusText.Text = "Tệp trống.";
            return;
        }

        if (content.LongLength > MaxAvatarBytes)
        {
            StatusText.Text = "Ảnh đại diện không được vượt quá 5 MB.";
            return;
        }

        string? extension = Path.GetExtension(dialog.FileName)?.ToLowerInvariant();

        if (extension is null || !AllowedExtensions.Contains(extension))
        {
            StatusText.Text = "Chỉ chấp nhận ảnh JPEG, PNG hoặc WebP.";
            return;
        }

        UploadAvatarButton.IsEnabled = false;
        StatusText.Text = "";

        try
        {
            var token = await _connection.RequestAvatarUploadTokenAsync();

            if (!token.Success || token.TransferToken is null)
            {
                StatusText.Text = token.Message;
                return;
            }

            bool stored = await _connection.UploadAvatarAsync(
                token.TransferToken,
                token.Host,
                token.Port ?? FileTransferLimits.DefaultTransferPort,
                content);

            if (!stored)
            {
                StatusText.Text =
                    "Server từ chối ảnh đại diện (định dạng hoặc kích thước không hợp lệ).";
                return;
            }

            ShowAvatar(content);
            // M3-T5: theme-aware success color.
            StatusText.SetResourceReference(
                TextBlock.ForegroundProperty, "SuccessAccentBrush");
            StatusText.Text = "Đã cập nhật ảnh đại diện.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException ||
            ex is System.Net.Sockets.SocketException ||
            ex is EndOfStreamException)
        {
            StatusText.Text = "Không tải lên được ảnh đại diện. Vui lòng thử lại.";
        }
        finally
        {
            UploadAvatarButton.IsEnabled = _connection.IsConnected;
        }
    }

    /// <summary>
    /// Avatar removal is NOT part of P0 (M3-T4 final verification):
    /// the button is permanently hidden in XAML; this handler exists
    /// only because the XAML references it. It must never run.
    /// </summary>
    private void RemoveAvatarButton_Click(
        object sender, RoutedEventArgs e)
    {
    }

    /// <summary>
    /// Opens the Biology editor dialog (own profile only). On success
    /// the summary rows are refreshed from the dialog's saved result.
    /// </summary>
    private async void EditBiologyButton_Click(
        object sender, RoutedEventArgs e)
    {
        var dialog = new BiologyEditDialog(
            _connection,
            DisplayNameBox.Text.Trim(),
            BirthDateValue.Text == "Chưa có dữ liệu" ? null : BirthDateValue.Text,
            GenderValue.Text == "Chưa có dữ liệu" ? null : GenderValue.Text,
            AddressValue.Text == "Chưa có dữ liệu" ? null : AddressValue.Text,
            PhoneValue.Text == "Chưa có dữ liệu" ? null : PhoneValue.Text)
        {
            Owner = this
        };

        bool? saved = await dialog.ShowDialogWithSaveAsync();

        if (saved == true && dialog.SavedResult is not null)
        {
            BirthDateValue.Text = string.IsNullOrWhiteSpace(dialog.SavedResult.BirthDate)
                ? "Chưa có dữ liệu"
                : dialog.SavedResult.BirthDate.Trim();
            GenderValue.Text = string.IsNullOrWhiteSpace(dialog.SavedResult.Gender)
                ? "Chưa có dữ liệu"
                : dialog.SavedResult.Gender.Trim();
            AddressValue.Text = string.IsNullOrWhiteSpace(dialog.SavedResult.Address)
                ? "Chưa có dữ liệu"
                : dialog.SavedResult.Address.Trim();
            PhoneValue.Text = string.IsNullOrWhiteSpace(dialog.SavedResult.PhoneNumber)
                ? "Chưa có dữ liệu"
                : dialog.SavedResult.PhoneNumber.Trim();

            StatusText.SetResourceReference(
                TextBlock.ForegroundProperty, "SuccessAccentBrush");
            StatusText.Text = "Đã cập nhật thông tin Biology.";
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        string displayName = DisplayNameBox.Text.Trim();

        if (displayName.Length is < 1 or > 100)
        {
            StatusText.Text = "Tên hiển thị phải có 1 đến 100 ký tự.";
            return;
        }

        SaveButton.IsEnabled = false;
        StatusText.Text = "";

        try
        {
            Contracts.UsersProfileResult result =
                await _connection.UpdateDisplayNameAsync(displayName);

            if (!result.Success)
            {
                StatusText.Text = result.Message;
                return;
            }

            DisplayNameBox.Text = result.DisplayName ?? displayName;
            // M3-T5: theme-aware success color.
            StatusText.SetResourceReference(
                TextBlock.ForegroundProperty, "SuccessAccentBrush");
            StatusText.Text = "Đã cập nhật tên hiển thị.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không cập nhật được hồ sơ. Vui lòng thử lại.";
        }
        finally
        {
            SaveButton.IsEnabled = _connection.IsConnected;
        }
    }
}
