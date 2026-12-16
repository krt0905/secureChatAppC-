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
/// M4-T6 conversation list dialog (P0 MSG-03). Lists the caller's own
/// PRIVATE conversations (server-side filtered by the authenticated
/// identity) with the other participant's public data, the last
/// message preview and the last activity timestamp, ordered by most
/// recent activity. Opening a conversation (double-click or the
/// "Mở" button) reuses the existing M4-T5 PrivateChatWindow with the
/// conversation id — no new messaging path is introduced.
///
/// Blocked conversations remain listed (blocking only rejects new
/// sends); existing history is preserved.
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other windows.
/// </summary>
public partial class ConversationListWindow : Window
{
    /// <summary>Row model for the conversation list.</summary>
    public sealed record ConversationRow(
        long ConversationId,
        string OtherUsername,
        string DisplayName,
        string? AvatarPath,
        string? LastMessagePreview,
        DateTimeOffset? LastMessageAtUtc)
    {
        /// <summary>First letter shown in the avatar placeholder.
        /// Username privacy (P0): derived from the display name (with
        /// a neutral fallback), never from the login username.</summary>
        public string Initial =>
            string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName.Trim()[..1].ToUpperInvariant();

        /// <summary>Username privacy (P0): presentation label — the
        /// display name with a neutral fallback, never the login
        /// username.</summary>
        public string DisplayLabel =>
            string.IsNullOrWhiteSpace(DisplayName)
                ? "Người dùng"
                : DisplayName.Trim();

        /// <summary>Truncated last message preview (single line).</summary>
        public string PreviewText =>
            string.IsNullOrEmpty(LastMessagePreview)
                ? "(chưa có tin nhắn)"
                : LastMessagePreview.Length <= 60
                    ? LastMessagePreview
                    : LastMessagePreview[..60] + "…";

        /// <summary>Human-readable last activity timestamp.</summary>
        public string LastActivityText =>
            LastMessageAtUtc.HasValue
                ? LastMessageAtUtc.Value.ToLocalTime().ToString("dd/MM HH:mm")
                : "";

        /// <summary>M6-T3 (NOTI-04): unread badge text (empty when 0).</summary>
        public string UnreadCountText { get; init; } = "";

        /// <summary>M6-T3 (NOTI-04): badge visibility (Collapsed when 0).</summary>
        public System.Windows.Visibility UnreadBadgeVisibility { get; init; } =
            System.Windows.Visibility.Collapsed;
    }

    private readonly IChatTransport _connection;
    private readonly string _myUsername;

    public ConversationListWindow(IChatTransport connection, string myUsername)
    {
        InitializeComponent();

        _connection = connection;
        _myUsername = myUsername;

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);

        Loaded += async (_, _) => await LoadConversationsAsync();
    }

    private async Task LoadConversationsAsync()
    {
        ConversationsList.ItemsSource = null;
        StatusText.Text = "Đang tải cuộc trò chuyện...";

        try
        {
            Contracts.ConversationsListResult result =
                await _connection.ListConversationsAsync();

            if (!result.Success)
            {
                StatusText.Text = ConversationErrorToVietnamese(
                    result.ErrorCode, result.Message);
                return;
            }

            var rows = result.Conversations
                .Select(c => new ConversationRow(
                    c.ConversationId,
                    c.OtherUsername,
                    c.OtherDisplayName,
                    c.AvatarPath,
                    c.LastMessagePreview,
                    c.LastMessageAtUtc))
                .ToList();

            // M6-T3 (NOTI-04): fetch each conversation's unread count.
            // A failed count simply leaves the badge hidden — the list
            // itself must still load.
            var unread = new Dictionary<long, long>();

            foreach (ConversationRow row in rows)
            {
                try
                {
                    Contracts.UnreadCountResult count =
                        await _connection.GetUnreadCountAsync(row.ConversationId);

                    if (count.Success && count.UnreadCount is > 0)
                        unread[row.ConversationId] = count.UnreadCount.Value;
                }
                catch (Exception ex) when (
                    ex is IOException ||
                    ex is InvalidOperationException ||
                    ex is TimeoutException ||
                    ex is ObjectDisposedException)
                {
                    // Badge stays hidden for this conversation.
                }
            }

            ConversationsList.ItemsSource = rows
                .Select(r =>
                {
                    bool hasUnread = unread.TryGetValue(
                        r.ConversationId, out long count);

                    return r with
                    {
                        UnreadCountText = hasUnread
                            ? (count > 99 ? "99+" : count.ToString())
                            : "",
                        UnreadBadgeVisibility = hasUnread
                            ? System.Windows.Visibility.Visible
                            : System.Windows.Visibility.Collapsed
                    };
                })
                .ToList();

            StatusText.Text = result.Conversations.Count == 0
                ? "Bạn chưa có cuộc trò chuyện nào."
                : $"Bạn có {result.Conversations.Count} cuộc trò chuyện.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không tải được cuộc trò chuyện. Vui lòng thử lại.";
        }
    }

    private void OpenConversation(ConversationRow row)
    {
        // M6-T3 (NOTI-04): mark the conversation read up to the newest
        // visible message (the preview's source). Fire-and-forget: a
        // failure only means the badge may reappear on next refresh.
        _ = MarkConversationReadAsync(row.ConversationId);

        // Reuse the existing M4-T5 private chat implementation: the
        // conversation id addresses the existing PRIVATE conversation,
        // so no duplicate is created and the full history loads there.
        // R7.3-01: the Display Name is carried so the title never
        // falls back to the login username.
        var window = new PrivateChatWindow(
            _connection, _myUsername, row.OtherUsername, row.ConversationId,
            displayName: row.DisplayName)
        {
            Owner = this
        };

        window.Show();
    }

    private async Task MarkConversationReadAsync(long conversationId)
    {
        try
        {
            await _connection.MarkConversationReadAsync(
                conversationId, messageId: long.MaxValue);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            // Non-fatal: the badge may reappear on next refresh.
        }
    }

    private void OpenConversationButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not ConversationRow row ||
            string.IsNullOrWhiteSpace(row.OtherUsername))
        {
            return;
        }

        OpenConversation(row);
    }

    private void ConversationsList_MouseDoubleClick(
        object sender, MouseButtonEventArgs e)
    {
        if (ConversationsList.SelectedItem is not ConversationRow row ||
            string.IsNullOrWhiteSpace(row.OtherUsername))
        {
            return;
        }

        OpenConversation(row);
    }

    /// <summary>
    /// Maps server error codes to clear Vietnamese feedback.
    /// </summary>
    private static string ConversationErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
