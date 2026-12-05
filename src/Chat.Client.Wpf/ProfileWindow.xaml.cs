using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M3-T3 profile dialog (SRS USER-01/USER-02). Shows the immutable
/// username and lets the owner edit the display name. When opened for
/// another user the display-name editor is disabled (server-side
/// authorization would reject the change anyway; the UI mirrors that).
/// Avatar reference support is prepared in the protocol
/// (avatar_path field) but file upload is intentionally not
/// implemented yet.
/// </summary>
public partial class ProfileWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly bool _isOwnProfile;

    public ProfileWindow(
        IChatTransport connection,
        string username,
        bool isOwnProfile)
    {
        InitializeComponent();

        _connection = connection;
        _isOwnProfile = isOwnProfile;

        UsernameBox.Text = username;
        TitleText.Text = isOwnProfile
            ? "Hồ sơ của tôi"
            : $"Hồ sơ: {username}";

        if (!isOwnProfile)
        {
            DisplayNameBox.IsEnabled = false;
            SaveButton.Visibility = Visibility.Collapsed;
        }

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);
    }

    /// <summary>
    /// Loads the profile from the server and fills the fields.
    /// Returns false when the profile could not be loaded.
    /// </summary>
    public async Task<bool> LoadAsync()
    {
        SaveButton.IsEnabled = false;

        try
        {
            Contracts.UsersProfileResult result =
                await _connection.GetProfileAsync(UsernameBox.Text);

            if (!result.Success)
            {
                StatusText.Text = result.Message;
                return false;
            }

            DisplayNameBox.Text = result.DisplayName ?? "";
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
            StatusText.Foreground =
                System.Windows.Media.Brushes.SeaGreen;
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
