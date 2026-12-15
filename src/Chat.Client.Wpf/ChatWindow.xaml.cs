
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

    private long? _oldestHistoryId;
    private bool _hasMoreHistory = true;
    private bool _historyPending;
    private bool _initialHistoryLoaded;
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

        Loaded += async (_, _) => await LoadHistoryAsync(older: false);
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
                case "chat.receive":
                    {
                        long? id = ReadLong(message.Payload, "messageId");
                        string sender =
                            ReadString(message.Payload, "sender") ?? "?";
                        string text =
                            ReadString(message.Payload, "text") ?? "";

                        AddLiveMessage(id, $"{sender}: {text}");
                        break;
                    }

                case "history.result":
                    DisplayHistory(message.Payload);
                    break;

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
                SendButton.IsEnabled = false;
                HistoryButton.IsEnabled = false;
            }
        });
    }

    private async void SendButton_Click(
        object sender, RoutedEventArgs e)
    {
        await SendMessageAsync();
    }

    private async void MessageTextBox_KeyDown(
        object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter &&
            Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await SendMessageAsync();
        }
    }

    private async Task SendMessageAsync()
    {
        string text = MessageTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(text))
            return;

        if (text.Length > 4000)
        {
            AddLiveMessage(null, "[LỖI] Tin nhắn tối đa 4000 ký tự.");
            return;
        }

        SendButton.IsEnabled = false;

        try
        {
            var message = new ChatMessage
            {
                Type = "chat.send",
                RequestId = Guid.NewGuid().ToString("N"),
                Payload = JsonSerializer.SerializeToElement(new { text })
            };

            await _connection.SendAsync(message);
            MessageTextBox.Clear();
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is ObjectDisposedException)
        {
            AddLiveMessage(null, "[LỖI] Không gửi được tin nhắn.");
        }
        finally
        {
            SendButton.IsEnabled = _connection.IsConnected;
            MessageTextBox.Focus();
        }
    }

    private async void HistoryButton_Click(
        object sender, RoutedEventArgs e)
    {
        await LoadHistoryAsync(older: true);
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

        await ShowProfileAsync(username, isOwnProfile: false);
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
        SendButton.IsEnabled = false;
        HistoryButton.IsEnabled = false;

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
                SendButton.IsEnabled = _connection.IsConnected;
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

    private async Task LoadHistoryAsync(bool older)
    {
        if (_historyPending)
            return;

        if (older && (!_hasMoreHistory || !_oldestHistoryId.HasValue))
            return;

        _historyPending = true;
        HistoryButton.IsEnabled = false;

        try
        {
            var request = new ChatMessage
            {
                Type = "history.get",
                RequestId = Guid.NewGuid().ToString("N"),
                Payload = JsonSerializer.SerializeToElement(new
                {
                    limit = 50,
                    beforeId = older ? _oldestHistoryId : null
                })
            };

            await _connection.SendAsync(request);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is ObjectDisposedException)
        {
            AddLiveMessage(null, "[LỖI] Không tải được lịch sử chat.");
            _historyPending = false;
        }
        finally
        {
            HistoryButton.IsEnabled =
                !_historyPending && _hasMoreHistory &&
                _connection.IsConnected;
        }
    }

    private void DisplayHistory(JsonElement payload)
    {
        if (!payload.TryGetProperty(
                "messages", out JsonElement items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            _historyPending = false;
            return;
        }

        var page = items.EnumerateArray().Select(item =>
        {
            long id = item.GetProperty("messageId").GetInt64();
            string sender =
                ReadString(item, "sender") ?? "?";
            string text =
                ReadString(item, "text") ?? "";
            string time =
                ReadString(item, "sentAtUtc") ?? "";

            return new ChatLine(
                id, $"[{time}] {sender}: {text}");
        }).ToList();

        bool olderPage = _initialHistoryLoaded;

        if (!olderPage)
        {
            // Tin nhắn trực tiếp có thể đến trong lúc tải trang đầu.
            // Chỉ thêm những ID chưa có trong danh sách.
            foreach (ChatLine line in page)
            {
                if (line.Id.HasValue &&
                    _knownMessageIds.Add(line.Id.Value))
                {
                    _messages.Add(line);
                }
            }

            _initialHistoryLoaded = true;
        }
        else
        {
            // Server trả từng trang theo thứ tự cũ -> mới.
            // Chèn trang cũ ở đầu danh sách.
            for (int i = page.Count - 1; i >= 0; i--)
            {
                ChatLine line = page[i];

                if (line.Id.HasValue &&
                    _knownMessageIds.Add(line.Id.Value))
                {
                    _messages.Insert(0, line);
                }
            }
        }

        long? pageOldestId = page
            .Where(x => x.Id.HasValue)
            .Select(x => x.Id!.Value)
            .DefaultIfEmpty()
            .Min();

        if (pageOldestId.HasValue &&
            pageOldestId.Value > 0 &&
            (!_oldestHistoryId.HasValue ||
             pageOldestId.Value < _oldestHistoryId.Value))
        {
            _oldestHistoryId = pageOldestId.Value;
        }

        _hasMoreHistory =
            ReadBool(payload, "hasMore");

        _historyPending = false;
        HistoryButton.Content = _hasMoreHistory
            ? "Tải tin nhắn cũ hơn"
            : "Đã tải hết lịch sử";

        HistoryButton.IsEnabled =
            _hasMoreHistory && _connection.IsConnected;

        if (!olderPage && _messages.Count > 0)
            MessagesList.ScrollIntoView(_messages[^1]);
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
