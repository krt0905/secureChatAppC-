using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M4-T3 friend-list dialog (P0 FRIEND-01/05). Lists the caller's
/// accepted friendships (bidirectional, each friend exactly once) and
/// lets the user open a friend's public profile or remove the
/// friendship after an explicit confirmation.
///
/// Removing only deletes the friendship: accounts, message history
/// and block state are untouched (server-enforced).
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other windows.
/// </summary>
public partial class FriendListWindow : Window
{
    /// <summary>Row model for the friends list. Username is carried
    /// for INTERNAL identity only (profile/chat/remove calls) — it is
    /// never rendered and never included in status text (R7.2-02).</summary>
    public sealed record FriendRow(
        string Username,
        string DisplayName,
        string? AvatarPath)
    {
        /// <summary>First letter shown in the avatar placeholder —
        /// derived from the DISPLAY NAME so the username never leaks
        /// through the initial (R7.2-02).</summary>
        public string Initial =>
            string.IsNullOrWhiteSpace(DisplayName)
                ? "?"
                : DisplayName.Trim()[..1].ToUpperInvariant();

        /// <summary>Safe display label: the Display Name, falling back
        /// to a neutral placeholder when empty — NEVER the username
        /// (approved product policy, R7.2-02).</summary>
        public string DisplayLabel =>
            string.IsNullOrWhiteSpace(DisplayName)
                ? "(không có tên hiển thị)"
                : DisplayName.Trim();
    }

    private readonly IChatTransport _connection;

    /// <summary>Round 6 issue 6: raised when the user clicks
    /// "Nhắn tin" on a friend row. The host (ChatWindow) opens the
    /// PRIVATE conversation in the EMBEDDED workspace — the dialog
    /// itself never opens a chat window and closes itself so the
    /// workspace is visible immediately.</summary>
    public event EventHandler<string>? ChatRequested;

    public FriendListWindow(IChatTransport connection)
    {
        InitializeComponent();

        _connection = connection;

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);

        Loaded += async (_, _) => await LoadFriendsAsync();
    }

    private async Task LoadFriendsAsync()
    {
        FriendsList.ItemsSource = null;
        StatusText.Text = "Đang tải danh sách bạn bè...";

        try
        {
            Contracts.FriendsListResult result =
                await _connection.ListFriendsAsync();

            if (!result.Success)
            {
                StatusText.Text = FriendErrorToVietnamese(
                    result.ErrorCode, result.Message);
                return;
            }

            FriendsList.ItemsSource = result.Friends
                .Select(f => new FriendRow(
                    f.Username, f.DisplayName, f.AvatarPath))
                .ToList();

            StatusText.Text = result.Friends.Count == 0
                ? "Bạn chưa có người bạn nào."
                : $"Bạn có {result.Friends.Count} người bạn.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không tải được danh sách bạn bè. Vui lòng thử lại.";
        }
    }

    private async void ViewProfileButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not FriendRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        var window = new ProfileWindow(_connection, row.Username, isOwnProfile: false)
        {
            Owner = this
        };

        // Load before showing so failures surface as a message box
        // instead of an empty dialog (same pattern as SearchWindow).
        bool loaded = await window.LoadAsync();

        if (!loaded)
        {
            MessageBox.Show(
                this,
                "Không tải được hồ sơ. Người dùng có thể không tồn tại.",
                "Hồ sơ",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        window.ShowDialog();
    }

    /// <summary>Round 6 issue 6: "Nhắn tin" — raises ChatRequested so
    /// the host ChatWindow opens the PRIVATE conversation in its
    /// embedded workspace, then closes this dialog.</summary>
    private void ChatButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not FriendRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        ChatRequested?.Invoke(this, row.Username);
        Close();
    }

    private async void FriendsList_MouseDoubleClick(
        object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FriendsList.SelectedItem is not FriendRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        var window = new ProfileWindow(_connection, row.Username, isOwnProfile: false)
        {
            Owner = this
        };

        bool loaded = await window.LoadAsync();

        if (!loaded)
        {
            MessageBox.Show(
                this,
                "Không tải được hồ sơ. Người dùng có thể không tồn tại.",
                "Hồ sơ",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        window.ShowDialog();
    }

    private async void RemoveFriendButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not FriendRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        // Explicit confirmation before removal (M4-T3 requirement).
        // R7.2-02: the confirmation text shows the DISPLAY NAME, never
        // the login username.
        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"Bạn có chắc muốn xóa {row.DisplayLabel} khỏi danh sách bạn bè?\n" +
            "Lịch sử trò chuyện sẽ không bị xóa.",
            "Xóa kết bạn",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        button.IsEnabled = false;
StatusText.Text = $"Đang xóa {row.DisplayLabel} khỏi danh sách bạn bè...";

        try
        {
            Contracts.FriendsResult result =
                await _connection.RemoveFriendAsync(row.Username);

            if (result.Success)
            {
                StatusText.Text = $"Đã xóa {row.DisplayLabel} khỏi danh sách bạn bè.";

                // Refresh so the removed friend disappears from the list.
                await LoadFriendsAsync();
            }
            else
            {
                StatusText.Text = FriendErrorToVietnamese(
                    result.ErrorCode, result.Message);
                button.IsEnabled = true;
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không xóa được kết bạn. Vui lòng thử lại.";
            button.IsEnabled = true;
        }
    }

    /// <summary>
    /// M4-T3: maps server error codes to clear Vietnamese feedback.
    /// </summary>
    private static string FriendErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "invalid_username" => "Tên đăng nhập không hợp lệ.",
        "not_found" => "Hai người không phải là bạn bè.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
