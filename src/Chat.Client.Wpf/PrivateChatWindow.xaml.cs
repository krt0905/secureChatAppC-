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
/// M4-T5 private chat window (P0 MSG-01/02). One window per
/// conversation: loads the authorized history on open, sends messages
/// via private.send (idempotent operationId), and appends incoming
/// private.received events for this conversation.
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other windows.
/// </summary>
public partial class PrivateChatWindow : Window
{
    public sealed record PrivateLine(long Id, string Text);

    private readonly IChatTransport _connection;
    private readonly string _myUsername;
    private readonly string _recipientUsername;
    private readonly ObservableCollection<PrivateLine> _messages = new();
    private readonly HashSet<long> _knownMessageIds = new();

    private long? _conversationId;
    private long? _oldestMessageId;
    private bool _hasMoreHistory = true;
    private bool _historyPending;
    private bool _closing;

    public PrivateChatWindow(
        IChatTransport connection,
        string myUsername,
        string recipientUsername,
        long? conversationId = null)
    {
        InitializeComponent();

        _connection = connection;
        _myUsername = myUsername;
        _recipientUsername = recipientUsername;
        _conversationId = conversationId;

        TitleText.Text = $"Trò chuyện với {recipientUsername}";
        MessagesList.ItemsSource = _messages;

        _connection.MessageReceived += OnMessageReceived;
        _connection.Disconnected += OnDisconnected;

        Loaded += async (_, _) => await LoadHistoryAsync(older: false);
    }

    private void OnMessageReceived(ChatMessage message)
    {
        if (message.Type != MessageTypes.PrivateReceived)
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

            Contracts.PrivateSendResult result = await _connection.SendPrivateMessageAsync(
                _conversationId, _recipientUsername, operationId, text);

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
            // No conversation yet (nothing ever sent) — nothing to load.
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
            Contracts.PrivateHistoryResult result = await _connection.GetPrivateHistoryAsync(
                _conversationId.Value,
                older ? _oldestMessageId : null,
                limit: 50);

            if (!result.Success)
            {
                StatusText.Text = ErrorToVietnamese(result.ErrorCode, result.Message);
                return;
            }

            var page = result.Messages
                .Select(m => new PrivateLine(
                    m.MessageId,
                    $"[{m.CreatedAtUtc:dd/MM HH:mm}] {m.SenderUsername}: {m.Text}"))
                .ToList();

            if (!older)
            {
                foreach (PrivateLine line in page)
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
                    PrivateLine line = page[i];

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

    private void AddMessage(long id, string text)
    {
        if (!_knownMessageIds.Add(id))
            return;

        _messages.Add(new PrivateLine(id, text));
        MessagesList.ScrollIntoView(_messages[^1]);
    }

    /// <summary>
    /// Maps server error codes to clear Vietnamese feedback.
    /// </summary>
    private static string ErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "self_message" => "Bạn không thể tự nhắn tin cho chính mình.",
        "not_found" => "Không tìm thấy người dùng hoặc cuộc trò chuyện này.",
        "blocked" => "Không thể gửi tin nhắn đến người dùng này.",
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
