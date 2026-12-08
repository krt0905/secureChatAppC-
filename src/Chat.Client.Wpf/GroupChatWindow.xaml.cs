using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M5-T4 group chat window (P0 GROUP-02). One window per GROUP
/// conversation: sends messages via groups.send (idempotent
/// operationId), appends incoming groups.received events for this
/// conversation, and (M5-T5) loads the authorized group history on
/// open with keyset pagination ("load older" button). The server
/// enforces the history_access_from boundary — the window only
/// renders what the server authorized.
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other windows.
/// </summary>
public partial class GroupChatWindow : Window
{
    public sealed record GroupLine(long Id, string Text);

    private readonly IChatTransport _connection;
    private readonly string _myUsername;
    private readonly ObservableCollection<GroupLine> _messages = new();
    private readonly HashSet<long> _knownMessageIds = new();

    private long? _conversationId;
    private long? _oldestMessageId;
    private bool _hasMoreHistory = true;
    private bool _historyPending;
    private bool _closing;

    public GroupChatWindow(
        IChatTransport connection,
        string myUsername,
        string groupName,
        long conversationId)
    {
        InitializeComponent();

        _connection = connection;
        _myUsername = myUsername;
        _conversationId = conversationId;

        TitleText.Text = $"Nhóm: {groupName}";
        MessagesList.ItemsSource = _messages;

        _connection.MessageReceived += OnMessageReceived;
        _connection.Disconnected += OnDisconnected;

        // M5-T5: load the authorized history when the window opens.
        Loaded += async (_, _) => await LoadHistoryAsync(older: false);
    }

    private void OnMessageReceived(ChatMessage message)
    {
        if (message.Type != MessageTypes.GroupsReceived)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_closing)
                return;

            long? conversationId = ReadLong(message.Payload, "conversationId");

            // Only events for THIS conversation are displayed here.
            if (conversationId is null || conversationId != _conversationId)
                return;

            long messageId = ReadLong(message.Payload, "messageId") ?? 0;
            string sender = ReadString(message.Payload, "senderUsername") ?? "?";
            string text = ReadString(message.Payload, "text") ?? "";

            AddMessage(messageId, $"{sender}: {text}");
        });
    }

    private void OnDisconnected()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_closing)
            {
                StatusText.Text = "Đã mất kết nối với server.";
                SendButton.IsEnabled = false;
                HistoryButton.IsEnabled = false;
            }
        });
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        await SendMessageAsync();
    }

    private async void MessageTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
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
            StatusText.Text = "Tin nhắn tối đa 4000 ký tự.";
            return;
        }

        SendButton.IsEnabled = false;

        try
        {
            // Idempotency token: a retry with the same operationId
            // returns the original message instead of duplicating it.
            Guid operationId = Guid.NewGuid();

            Contracts.GroupSendResult result = await _connection.SendGroupMessageAsync(
                _conversationId!.Value, operationId, text);

            if (result.Success)
            {
                _conversationId = result.ConversationId;
                MessageTextBox.Clear();
                StatusText.Text = "";
                AddMessage(result.MessageId, $"{_myUsername}: {text}");
            }
            else
            {
                StatusText.Text = ErrorToVietnamese(result.ErrorCode, result.Message);
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không gửi được tin nhắn. Vui lòng thử lại.";
        }
        finally
        {
            SendButton.IsEnabled = _connection.IsConnected;
            MessageTextBox.Focus();
        }
    }

    private void AddMessage(long id, string text)
    {
        if (!_knownMessageIds.Add(id))
            return;

        _messages.Add(new GroupLine(id, text));
        MessagesList.ScrollIntoView(_messages[^1]);
    }

    // ------------------------------------------------------------------
    // M5-T5: authorized group history (keyset pagination)
    // ------------------------------------------------------------------

    private async void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadHistoryAsync(older: true);
    }

    private async Task LoadHistoryAsync(bool older)
    {
        if (_historyPending)
            return;

        if (!_conversationId.HasValue)
        {
            // No conversation id — nothing to load.
            _hasMoreHistory = false;
            HistoryButton.Content = "Đã tải hết lịch sử";
            HistoryButton.IsEnabled = false;
            return;
        }

        if (older && (!_hasMoreHistory || !_oldestMessageId.HasValue))
            return;

        _historyPending = true;
        HistoryButton.IsEnabled = false;

        try
        {
            Contracts.GroupHistoryResult result = await _connection.GetGroupHistoryAsync(
                _conversationId.Value,
                older ? _oldestMessageId : null,
                limit: 50);

            if (!result.Success)
            {
                StatusText.Text = ErrorToVietnamese(result.ErrorCode, result.Message);
                return;
            }

            var page = result.Messages
                .Select(m => new GroupLine(
                    m.MessageId,
                    $"[{m.CreatedAtUtc:dd/MM HH:mm}] {m.SenderUsername}: {m.Text}"))
                .ToList();

            if (!older)
            {
                foreach (GroupLine line in page)
                {
                    if (_knownMessageIds.Add(line.Id))
                        _messages.Add(line);
                }
            }
            else
            {
                // Server returns each page oldest → newest; insert the
                // older page at the top of the list.
                for (int i = page.Count - 1; i >= 0; i--)
                {
                    GroupLine line = page[i];

                    if (_knownMessageIds.Add(line.Id))
                        _messages.Insert(0, line);
                }
            }

            long? pageOldestId = result.Messages.Count > 0
                ? result.Messages.Min(m => m.MessageId)
                : null;

            if (pageOldestId.HasValue &&
                (!_oldestMessageId.HasValue ||
                 pageOldestId.Value < _oldestMessageId.Value))
            {
                _oldestMessageId = pageOldestId.Value;
            }

            _hasMoreHistory = result.HasMore;
            HistoryButton.Content = _hasMoreHistory
                ? "Tải tin nhắn cũ hơn"
                : "Đã tải hết lịch sử";

            if (!older && _messages.Count > 0)
                MessagesList.ScrollIntoView(_messages[^1]);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không tải được lịch sử. Vui lòng thử lại.";
        }
        finally
        {
            _historyPending = false;
            HistoryButton.IsEnabled =
                _hasMoreHistory && _connection.IsConnected;
        }
    }

    /// <summary>
    /// Maps server error codes to clear Vietnamese feedback.
    /// </summary>
    private static string ErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "group_not_found" => "Không tìm thấy nhóm này.",
        "not_member" => "Chỉ thành viên đang hoạt động của nhóm mới có thể xem hoặc gửi tin nhắn.",
        "not_admin" => "Chỉ quản trị viên của nhóm mới có thể thực hiện thao tác này.",
        "not_active_member" => "Người dùng này không phải thành viên đang hoạt động của nhóm.",
        "target_not_found" => "Không tìm thấy người dùng này.",
        "invalid_role" => "Vai trò yêu cầu không hợp lệ.",
        "last_admin" => "Nhóm phải còn ít nhất một quản trị viên đang hoạt động.",
        "admin_limit_reached" => "Nhóm đã đạt số lượng quản trị viên tối đa (3).",
        "invalid_text" => "Tin nhắn phải chứa 1 đến 4000 ký tự.",
        "invalid_request" => "Yêu cầu không hợp lệ.",
        "operation_conflict" => "Yêu cầu bị từ chối: mã thao tác đã được dùng cho một tin nhắn khác.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };

    // ------------------------------------------------------------------
    // M5-T6: group management & membership revocation
    // ------------------------------------------------------------------

    private async void LeaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        MessageBoxResult confirm = MessageBox.Show(
            this,
            "Bạn có chắc muốn rời nhóm này không?",
            "Rời nhóm",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        await RunManagementActionAsync(
            () => _connection.LeaveGroupAsync(_conversationId.Value),
            closeOnSuccess: true);
    }

    private async void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        string? target = PromptForUsername("Loại thành viên", "Tên đăng nhập cần loại:");

        if (string.IsNullOrWhiteSpace(target))
            return;

        await RunManagementActionAsync(
            () => _connection.RemoveGroupMemberAsync(_conversationId.Value, target));
    }

    private async void PromoteButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        string? target = PromptForUsername("Thăng quyền ADMIN", "Tên đăng nhập cần thăng ADMIN:");

        if (string.IsNullOrWhiteSpace(target))
            return;

        await RunManagementActionAsync(
            () => _connection.SetGroupMemberRoleAsync(
                _conversationId.Value, target, "ADMIN"));
    }

    private async void DemoteButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        string? target = PromptForUsername("Hạ quyền", "Tên đăng nhập cần hạ thành MEMBER:");

        if (string.IsNullOrWhiteSpace(target))
            return;

        await RunManagementActionAsync(
            () => _connection.SetGroupMemberRoleAsync(
                _conversationId.Value, target, "MEMBER"));
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        // O6: deleting a group always requires an explicit
        // confirmation — the action is irreversible for members.
        MessageBoxResult confirm = MessageBox.Show(
            this,
            "Bạn có chắc muốn XÓA nhóm này không? Lịch sử tin nhắn sẽ không thể xem tiếp và lời mời đang chờ sẽ bị hủy.",
            "Xóa nhóm",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
            return;

        await RunManagementActionAsync(
            () => _connection.DeleteGroupAsync(_conversationId.Value),
            closeOnSuccess: true);
    }

    /// <summary>
    /// Runs one management action with the buttons disabled, maps the
    /// outcome to Vietnamese feedback and optionally closes the
    /// window on success (leave/delete end this member's view of the
    /// group).
    /// </summary>
    private async Task RunManagementActionAsync(
        Func<Task<Contracts.GroupManagementResult>> action,
        bool closeOnSuccess = false)
    {
        SetManagementButtonsEnabled(false);

        try
        {
            Contracts.GroupManagementResult result = await action();

            if (result.Success)
            {
                StatusText.Text = result.Message;

                if (closeOnSuccess)
                {
                    _closing = true;
                    Close();
                }
            }
            else
            {
                StatusText.Text = ErrorToVietnamese(result.ErrorCode, result.Message);
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không thực hiện được thao tác. Vui lòng thử lại.";
        }
        finally
        {
            SetManagementButtonsEnabled(_connection.IsConnected);
        }
    }

    private void SetManagementButtonsEnabled(bool enabled)
    {
        LeaveButton.IsEnabled = enabled;
        RemoveButton.IsEnabled = enabled;
        PromoteButton.IsEnabled = enabled;
        DemoteButton.IsEnabled = enabled;
        DeleteButton.IsEnabled = enabled;
    }

    /// <summary>
    /// Minimal input dialog for a target username (M5-T6 keeps the
    /// UI minimal — no member list is fetched; the server resolves
    /// and authorizes the target).
    /// </summary>
    private static string? PromptForUsername(string title, string prompt)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 320,
            Height = 150,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };

        var stack = new System.Windows.Controls.StackPanel { Margin = new Thickness(15) };

        var label = new System.Windows.Controls.TextBlock { Text = prompt };

        var input = new System.Windows.Controls.TextBox
        {
            Margin = new Thickness(0, 8, 0, 12)
        };

        System.Windows.Automation.AutomationProperties.SetAutomationId(
            input, "GroupTargetUsernameInput");

        var buttons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var ok = new System.Windows.Controls.Button
        {
            Content = "Xác nhận",
            Width = 80,
            IsDefault = true
        };

        var cancel = new System.Windows.Controls.Button
        {
            Content = "Hủy",
            Width = 80,
            Margin = new Thickness(8, 0, 0, 0),
            IsCancel = true
        };

        ok.Click += (_, _) => { dialog.DialogResult = true; };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        stack.Children.Add(label);
        stack.Children.Add(input);
        stack.Children.Add(buttons);
        dialog.Content = stack;

        input.Focus();

        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private static long? ReadLong(JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt64(out long result)
            ? result
            : null;
    }

    private static string? ReadString(JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        _connection.MessageReceived -= OnMessageReceived;
        _connection.Disconnected -= OnDisconnected;
        base.OnClosed(e);
    }
}
