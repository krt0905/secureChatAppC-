using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M4-T1 user search dialog (P0 USER-04). Searches for other accounts
/// by username or display name (partial, case-insensitive; server
/// enforces the same rules) and opens the existing public
/// ProfileWindow for a selected result.
///
/// Results contain public data only — the server never returns
/// password material, session data or private settings. The
/// requesting user is excluded server-side.
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other windows.
/// </summary>
public partial class SearchWindow : Window
{
    /// <summary>Row model for the results list. Username is carried
    /// for INTERNAL identity only (profile navigation, friend
    /// requests, blocking) — it is never rendered, never placed in a
    /// tooltip and never included in status/error text (R7.2-02).
    /// Display Name is NOT unique; it is display-only.</summary>
    public sealed record SearchRow(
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

    public SearchWindow(IChatTransport connection)
    {
        InitializeComponent();

        _connection = connection;

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);

        Loaded += (_, _) => QueryBox.Focus();
    }

    private async void SearchButton_Click(
        object sender, RoutedEventArgs e)
    {
        await SearchAsync();
    }

    private async void QueryBox_KeyDown(
        object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SearchAsync();
        }
    }

    private async Task SearchAsync()
    {
        string query = QueryBox.Text.Trim();

        if (query.Length == 0)
        {
            ResultsList.ItemsSource = null;
            StatusText.Text = "Nhập tên đăng nhập hoặc tên hiển thị để tìm kiếm.";
            return;
        }

        SearchButton.IsEnabled = false;
        StatusText.Text = "Đang tìm kiếm...";

        try
        {
            Contracts.UsersSearchResult result =
                await _connection.SearchUsersAsync(query);

            if (!result.Success)
            {
                ResultsList.ItemsSource = null;
                StatusText.Text = result.Message;
                return;
            }

            ResultsList.ItemsSource = result.Users
                .Select(u => new SearchRow(u.Username, u.DisplayName, u.AvatarPath))
                .ToList();

            StatusText.Text = result.Users.Count == 0
                ? "Không tìm thấy người dùng nào phù hợp."
                : $"Tìm thấy {result.Users.Count} người dùng.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            ResultsList.ItemsSource = null;
            StatusText.Text = "Không thực hiện được tìm kiếm. Vui lòng thử lại.";
        }
        finally
        {
            SearchButton.IsEnabled = _connection.IsConnected;
        }
    }

    private async void ResultsList_MouseDoubleClick(
        object sender, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        var window = new ProfileWindow(_connection, row.Username, isOwnProfile: false)
        {
            Owner = this
        };

        // Load before showing so failures surface as a message box
        // instead of an empty dialog (same pattern as ChatWindow).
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

    /// <summary>
    /// M4-T2: sends a friend request to the row's user. The button's
    /// Tag carries the SearchRow, so the click works regardless of
    /// which row is selected.
    /// </summary>
    private async void AddFriendButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not SearchRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        button.IsEnabled = false;
        StatusText.Text = $"Đang gửi lời mời kết bạn đến {row.DisplayLabel}...";

        try
        {
            Contracts.FriendsResult result =
                await _connection.SendFriendRequestAsync(row.Username);

            StatusText.Text = result.Success
                ? $"Đã gửi lời mời kết bạn đến {row.DisplayLabel}."
                : FriendErrorToVietnamese(result.ErrorCode, result.Message);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không gửi được lời mời kết bạn. Vui lòng thử lại.";
        }
        finally
        {
            button.IsEnabled = _connection.IsConnected;
        }
    }

    /// <summary>
    /// M4-T4: blocks the row's user after an explicit confirmation.
    /// Blocking is directional and removes any existing friendship
    /// (server-enforced, atomic). The button's Tag carries the
    /// SearchRow, so the click works regardless of which row is
    /// selected.
    /// </summary>
    private async void BlockUserButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not SearchRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        // Explicit confirmation before blocking (M4-T4 requirement).
        // R7.2-02: the confirmation text shows the DISPLAY NAME, never
        // the login username.
        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"Bạn có chắc muốn chặn {row.DisplayLabel}?\n" +
            "Hai người sẽ không còn là bạn bè và lịch sử trò chuyện sẽ không bị xóa.",
            "Chặn người dùng",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        button.IsEnabled = false;
        StatusText.Text = $"Đang chặn {row.DisplayLabel}...";

        try
        {
            Contracts.BlocksResult result =
                await _connection.BlockUserAsync(row.Username);

            StatusText.Text = result.Success
                ? $"Đã chặn {row.DisplayLabel}."
                : BlockErrorToVietnamese(result.ErrorCode, result.Message);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không chặn được người dùng. Vui lòng thử lại.";
        }
        finally
        {
            button.IsEnabled = _connection.IsConnected;
        }
    }

    /// <summary>
    /// M4-T4: maps server error codes to clear Vietnamese feedback.
    /// </summary>
    private static string BlockErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "invalid_username" => "Tên đăng nhập không hợp lệ.",
        "self_block" => "Bạn không thể tự chặn chính mình.",
        "not_found" => "Không tìm thấy người dùng này.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };

    /// <summary>
    /// M4-T2: maps server error codes to clear Vietnamese feedback.
    /// </summary>
    private static string FriendErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "invalid_username" => "Tên đăng nhập không hợp lệ.",
        "not_found" => "Không tìm thấy người dùng này.",
        "self_request" => "Bạn không thể tự kết bạn với chính mình.",
        "duplicate_pending" => "Đã có lời mời kết bạn đang chờ giữa hai người.",
        "cooldown" => "Người này đã từ chối lời mời trước đây. Vui lòng thử lại sau.",
        "already_friends" => "Hai người đã là bạn bè.",
        "not_allowed" => "Người này không nhận lời mời kết bạn.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };

    /// <summary>
    /// M4-T5: opens a private chat with the row's user. Round 3: the
    /// chat opens in the MAIN window's embedded workspace (the
    /// ChatWindow is found via OwnedUsername) instead of a separate
    /// PrivateChatWindow; when no ChatWindow exists the legacy
    /// standalone window is still used. The button's Tag carries the
    /// SearchRow, so the click works regardless of which row is
    /// selected. No friendship is required (approved decision: any
    /// authenticated user may directly message another, except
    /// blocked sender).
    /// </summary>
    private void PrivateChatButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button ||
            e.Source is not System.Windows.Controls.Button source ||
            source.Tag is not SearchRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        // The logged-in username is resolved from the owner ChatWindow
        // chain via the transport's authenticated state; the private
        // window only needs it for display of own lines.
        ChatWindow? host = Application.Current.Windows
            .OfType<ChatWindow>()
            .FirstOrDefault(w => !string.IsNullOrEmpty(w.OwnedUsername));

        if (host is not null)
        {
            // R7.3-01: carry the Display Name so the chat title never
            // falls back to the login username.
            host.OpenPrivateChatFromSearch(row.Username, row.DisplayName);
            Close();
            return;
        }

        string myUsername = host?.OwnedUsername ?? "";

        var window = new PrivateChatWindow(
            _connection, myUsername, row.Username, displayName: row.DisplayName)
        {
            Owner = this
        };

        window.Show();
    }
}
