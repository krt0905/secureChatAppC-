using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M5-T4 group chat window (P0 GROUP-02). One window per GROUP
/// conversation: sends messages via groups.send (idempotent
/// operationId) and appends incoming groups.received events for this
/// conversation. No history button — authorized group history
/// retrieval is M5-T5 and intentionally out of scope here.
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

    /// <summary>
    /// Maps server error codes to clear Vietnamese feedback.
    /// </summary>
    private static string ErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "group_not_found" => "Không tìm thấy nhóm này.",
        "not_member" => "Chỉ thành viên đang hoạt động của nhóm mới có thể gửi tin nhắn.",
        "invalid_text" => "Tin nhắn phải chứa 1 đến 4000 ký tự.",
        "invalid_request" => "Yêu cầu không hợp lệ.",
        "operation_conflict" => "Yêu cầu bị từ chối: mã thao tác đã được dùng cho một tin nhắn khác.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };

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
