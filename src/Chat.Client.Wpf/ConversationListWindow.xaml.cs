using System;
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
        /// <summary>First letter shown in the avatar placeholder.</summary>
        public string Initial =>
            string.IsNullOrEmpty(OtherUsername) ? "?" : OtherUsername[..1].ToUpperInvariant();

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

            ConversationsList.ItemsSource = result.Conversations
                .Select(c => new ConversationRow(
                    c.ConversationId,
                    c.OtherUsername,
                    c.OtherDisplayName,
                    c.AvatarPath,
                    c.LastMessagePreview,
                    c.LastMessageAtUtc))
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
        // Reuse the existing M4-T5 private chat implementation: the
        // conversation id addresses the existing PRIVATE conversation,
        // so no duplicate is created and the full history loads there.
        var window = new PrivateChatWindow(
            _connection, _myUsername, row.OtherUsername, row.ConversationId)
        {
            Owner = this
        };

        window.Show();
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
