
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

public sealed record ChatLine(long? Id, string Text);

public partial class ChatWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly string _username;

    /// <summary>
    /// M4-T5: the logged-in username, readable by child windows
    /// (SearchWindow → PrivateChatWindow) for display purposes.
    /// </summary>
    internal string OwnedUsername => _username;
    private readonly ObservableCollection<ChatLine> _messages = new();
    private readonly ObservableCollection<string> _onlineUsers = new();
    private readonly HashSet<long> _knownMessageIds = new();

    private bool _closing;

    public ChatWindow(IChatTransport connection, string username)
    {
        InitializeComponent();

        _connection = connection;
        _username = username;

        UsernameLabel.Text = $"Đăng nhập: {username}";
        MessagesList.ItemsSource = _messages;
        OnlineUsersList.ItemsSource = _onlineUsers;

        _connection.MessageReceived += OnMessageReceived;
        _connection.Disconnected += OnDisconnected;

        // ROUND 2 Feature 2: no global chat history is loaded anymore —
        // this window is a navigation hub, not a conversation view.
    }

    /// <summary>
    /// M3-T5: runtime theme switch. Toggles Light/Dark and persists
    /// the choice locally. Client-only state: nothing is sent to the
    /// server.
    /// </summary>
    private void ThemeToggleButton_Click(
        object sender, RoutedEventArgs e)
    {
        ThemeManager.Toggle();
        UpdateThemeToggleIcon();
    }

    /// <summary>
    /// POST-M6 Bug 3: the sidebar theme button is now icon-only, so the
    /// toggle state is shown by swapping the vector icon (moon in light
    /// mode = switch to dark; sun in dark mode = switch to light) and
    /// the tooltip instead of replacing the button content.
    /// </summary>
    private void UpdateThemeToggleIcon()
    {
        if (ThemeToggleButton.Content is System.Windows.Controls.StackPanel panel
            && panel.Children.OfType<System.Windows.Shapes.Path>().FirstOrDefault()
                is System.Windows.Shapes.Path icon)
        {
            icon.Data = ThemeManager.Current == ThemeManager.Light
                ? Geometry.Parse(
                    "M20,13 A8,8 0 1,1 11,4 A6.5,6.5 0 0,0 20,13")
                : Geometry.Parse(
                    "M12,17 A5,5 0 1,0 12,7 A5,5 0 1,0 12,17 M12,1 L12,3 M12,21 L12,23 M4.2,4.2 L5.6,5.6 M18.4,18.4 L19.8,19.8 M1,12 L3,12 M21,12 L23,12 M4.2,19.8 L5.6,18.4 M18.4,5.6 L19.8,4.2");
        }

        ThemeToggleButton.ToolTip =
            ThemeManager.Current == ThemeManager.Light
                ? "Chuyển sang chế độ tối"
                : "Chuyển sang chế độ sáng";
    }

    private void OnMessageReceived(ChatMessage message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing)
                return;

            switch (message.Type)
            {
                // ROUND 2 Feature 2: "chat.receive" (global broadcast)
                // is intentionally NOT handled — global messaging was
                // removed. PRIVATE and GROUP pushes below are kept.

                case "presence.list":
                    _onlineUsers.Clear();

                    if (message.Payload.TryGetProperty(
                            "users", out JsonElement users) &&
                        users.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement user in users.EnumerateArray())
                        {
                            if (user.ValueKind == JsonValueKind.String)
                            {
                                string? name = user.GetString();

                                if (!string.IsNullOrWhiteSpace(name))
                                    _onlineUsers.Add(name);
                            }
                        }
                    }

                    break;

                case "presence.changed":
                    {
                        string? name =
                            ReadString(message.Payload, "username");

                        bool online =
                            ReadBool(message.Payload, "online");

                        if (string.IsNullOrWhiteSpace(name))
                            break;

                        if (online)
                        {
                            if (!_onlineUsers.Contains(name))
                                _onlineUsers.Add(name);
                        }
                        else
                        {
                            _onlineUsers.Remove(name);
                        }

                        break;
                    }

                case "chat.system":
                    {
                        string text =
                            ReadString(message.Payload, "text") ?? "";

                        AddLiveMessage(null, $"[HỆ THỐNG] {text}");
                        break;
                    }

                case "private.received":
                    {
                        // M4-T5: an incoming private message. The full
                        // conversation view lives in PrivateChatWindow
                        // (opened from search); here the global window
                        // shows a notification line so the message is
                        // never silently dropped.
                        string sender =
                            ReadString(message.Payload, "senderUsername") ?? "?";
                        string text =
                            ReadString(message.Payload, "text") ?? "";
                        long? messageId =
                            ReadLong(message.Payload, "messageId");

                        AddLiveMessage(
                            messageId,
                            $"[RIÊNG] {sender}: {text}");
                        break;
                    }

                case "groups.received":
                    {
                        // M5-T4: an incoming group message. The full
                        // conversation view lives in GroupChatWindow
                        // (opened from the sidebar); here the global
                        // window shows a notification line so the
                        // message is never silently dropped.
                        string sender =
                            ReadString(message.Payload, "senderUsername") ?? "?";
                        string groupName =
                            ReadString(message.Payload, "groupName") ?? "?";
                        string text =
                            ReadString(message.Payload, "text") ?? "";
                        long? messageId =
                            ReadLong(message.Payload, "messageId");

                        AddLiveMessage(
                            messageId,
                            $"[NHÓM {groupName}] {sender}: {text}");
                        break;
                    }

                case "groups.event":
                    {
                        // M6-T3 (O3): a post-commit group-management
                        // push event (member added/removed/left, role
                        // changed, group deleted). Shown as a system
                        // notification line so membership changes are
                        // never silent.
                        string eventType =
                            ReadString(message.Payload, "eventType") ?? "";
                        string groupName =
                            ReadString(message.Payload, "groupName") ?? "";
                        string actor =
                            ReadString(message.Payload, "actorUsername") ?? "?";
                        string target =
                            ReadString(message.Payload, "targetUsername") ?? "";

                        string text = eventType switch
                        {
                            "member_added" =>
                                $"{actor} đã thêm {target} vào nhóm \"{groupName}\".",
                            "member_removed" =>
                                $"{actor} đã xóa {target} khỏi nhóm \"{groupName}\".",
                            "member_left" =>
                                $"{actor} đã rời khỏi nhóm \"{groupName}\".",
                            "role_changed" =>
                                $"{actor} đã đổi vai trò của {target} trong nhóm \"{groupName}\".",
                            "group_deleted" =>
                                $"Nhóm \"{groupName}\" đã bị giải thể bởi {actor}.",
                            _ =>
                                $"[NHÓM {groupName}] Sự kiện: {eventType} (bởi {actor})."
                        };

                        AddLiveMessage(null, $"[NHÓM] {text}");
                        break;
                    }

                case "error":
                    {
                        string text =
                            ReadString(message.Payload, "message")
                            ?? "Lỗi không xác định từ server.";

                        AddLiveMessage(null, $"[LỖI] {text}");
                        break;
                    }
            }
        });
    }

    private void OnDisconnected()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_closing)
            {
                AddLiveMessage(
                    null,
                    "[HỆ THỐNG] Đã mất kết nối với server.");
            }
        });
    }

    // ------------------------------------------------------------------
    // M3-T3: user profile (view own / view public / edit display name)
    // ------------------------------------------------------------------

    private async void ProfileButton_Click(
        object sender, RoutedEventArgs e)
    {
        await ShowProfileAsync(_username, isOwnProfile: true);
    }

    // ------------------------------------------------------------------
    // M4-T1: user search (P0 USER-04)
    // ------------------------------------------------------------------

    private void SearchUsersButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new SearchWindow(_connection)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    // ------------------------------------------------------------------
    // M4-T6: conversation list (P0 MSG-03)
    // ------------------------------------------------------------------

    private void ConversationsButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new ConversationListWindow(_connection, _username)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    // ------------------------------------------------------------------
    // M5-T1: group creation (P0 GROUP-01)
    // ------------------------------------------------------------------

    private void CreateGroupButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new GroupCreationWindow(_connection, _username)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    // ------------------------------------------------------------------
    // M4-T2: incoming friend requests (P0 FRIEND-03/04)
    // ------------------------------------------------------------------

    private void FriendRequestsButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new FriendRequestsWindow(_connection)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    // ------------------------------------------------------------------
    // M5-T2: incoming group invitations (P0 GROUP-01 workflow)
    // ------------------------------------------------------------------

    private void GroupInvitationsButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new GroupInvitationsWindow(_connection)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    // ------------------------------------------------------------------
    // M5-T3: admin approval & membership (P0 GROUP-01 workflow)
    // ------------------------------------------------------------------

    private void GroupApprovalsButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new GroupApprovalsWindow(_connection)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    // ------------------------------------------------------------------
    // M5-T4: group messaging (P0 GROUP-02)
    // ------------------------------------------------------------------

    private void GroupChatButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new GroupChatEntryWindow(_connection, _username)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    // ------------------------------------------------------------------
    // M4-T3: friend list & remove friend (P0 FRIEND-01/05)
    // ------------------------------------------------------------------

    private void FriendListButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new FriendListWindow(_connection)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    // ------------------------------------------------------------------
    // M4-T4: blocked users list & unblock (P0 BLOCK-02/03)
    // ------------------------------------------------------------------

    private void BlockedListButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new BlockedListWindow(_connection)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    private async void OnlineUsersList_MouseDoubleClick(
        object sender, MouseButtonEventArgs e)
    {
        if (OnlineUsersList.SelectedItem is not string username ||
            string.IsNullOrWhiteSpace(username) ||
            username == _username)
        {
            return;
        }

        // ROUND 2 Feature 3: clicking an online user opens a PRIVATE
        // conversation with them (profile access stays available via
        // the explicit Profile sidebar button / search window).
        await OpenPrivateChatAsync(username);
    }

    /// <summary>
    /// ROUND 2 Feature 3: opens the PRIVATE conversation with the given
    /// user. The server resolves/creates the conversation and enforces
    /// all authorization (friendship/blocking) rules — the client only
    /// sends the target username.
    /// </summary>
    private async Task OpenPrivateChatAsync(string username)
    {
        try
        {
            var window = new PrivateChatWindow(_connection, _username, username)
            {
                Owner = this
            };

            window.Show();
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is ObjectDisposedException)
        {
            MessageBox.Show(
                this,
                "Không mở được cuộc trò chuyện. Vui lòng thử lại.",
                "Trò chuyện riêng",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        await Task.CompletedTask;
    }

    private async Task ShowProfileAsync(
        string username, bool isOwnProfile)
    {
        var window = new ProfileWindow(_connection, username, isOwnProfile)
        {
            Owner = this
        };

        // Load before showing so failures surface as a message box
        // instead of an empty dialog.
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

    private async void LogoutButton_Click(
        object sender, RoutedEventArgs e)
    {
        LogoutButton.IsEnabled = false;

        try
        {
            // Gửi auth.logout và chờ auth.result tương ứng (15s).
            AuthResponse result = await _connection.LogoutAsync();

            if (!result.Success)
            {
                AddLiveMessage(
                    null,
                    $"[LỖI] Đăng xuất thất bại: {result.Message}");
                LogoutButton.IsEnabled = _connection.IsConnected;
                return;
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            // Kết nối đã hỏng trong lúc đăng xuất — vẫn quay về màn
            // hình đăng nhập; trạng thái phía server sẽ tự dọn dẹp
            // khi server phát hiện kết nối đứt.
            AddLiveMessage(
                null,
                "[HỆ THỐNG] Kết nối đã đóng trong lúc đăng xuất.");
        }

        await ReturnToLoginAsync();
    }

    /// <summary>
    /// Returns to the login screen. The connection is handed over to a
    /// new MainWindow (still open after logout) unless it is dead, in
    /// which case it is disposed and MainWindow will reconnect.
    /// </summary>
    private async Task ReturnToLoginAsync()
    {
        _closing = true;

        _connection.MessageReceived -= OnMessageReceived;
        _connection.Disconnected -= OnDisconnected;

        bool connectionAlive = _connection.IsConnected;

        var loginWindow = new MainWindow();

        if (connectionAlive)
        {
            // Chuyển quyền sở hữu kết nối (vẫn mở) về cửa sổ đăng nhập.
            MarkConnectionTransferred();
            loginWindow.AdoptConnection(_connection);
        }
        else
        {
            await _connection.DisposeAsync();
        }

        loginWindow.Show();

        Close();
    }

    private void AddLiveMessage(long? id, string text)
    {
        if (id.HasValue && !_knownMessageIds.Add(id.Value))
            return;

        _messages.Add(new ChatLine(id, text));
        MessagesList.ScrollIntoView(_messages[^1]);
    }

    private static string? ReadString(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static long? ReadLong(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt64(out long result)
            ? result
            : null;
    }

    private static bool ReadBool(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.True;
    }

    protected override async void OnClosed(EventArgs e)
    {
        _closing = true;

        _connection.MessageReceived -= OnMessageReceived;
        _connection.Disconnected -= OnDisconnected;

        // Khi đăng xuất, quyền sở hữu kết nối đã được chuyển sang
        // MainWindow (ReturnToLoginAsync) — không dispose ở đây.
        if (!_logoutTransferredConnection)
            await _connection.DisposeAsync();

        base.OnClosed(e);
    }

    private bool _logoutTransferredConnection;

    /// <summary>
    /// Marks the connection as handed over to MainWindow during logout,
    /// so OnClosed does not dispose it.
    /// </summary>
    internal void MarkConnectionTransferred()
    {
        _logoutTransferredConnection = true;
    }
}
