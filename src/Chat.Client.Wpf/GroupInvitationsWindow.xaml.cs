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
/// M5-T2 incoming group-invitations dialog (P0 GROUP-01 workflow).
/// Lists the caller's INVITED group invitations and lets the target
/// Accept or Decline each one — only the invited target may respond
/// (enforced server-side). Accepting shows "waiting for admin
/// approval" (the invitation moves to WAITING_APPROVAL; membership
/// is created only after admin approval in M5-T3 — the user is NOT
/// shown as an active member). Declining preserves the row as
/// history server-side.
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other
/// windows. No existing window is rewritten.
/// </summary>
public partial class GroupInvitationsWindow : Window
{
    /// <summary>Row model for the invitations list.</summary>
    public sealed record InvitationRow(
        long InvitationId,
        long ConversationId,
        string GroupName,
        string InviterUsername,
        DateTimeOffset CreatedAtUtc,
        string Status,
        string InviterDisplayName = "")
    {
        /// <summary>Username privacy (P0): the inviter line uses the
        /// display name (neutral fallback) — never the login
        /// username.</summary>
        public string InviterText =>
            $"Mời bởi: {(string.IsNullOrWhiteSpace(InviterDisplayName)
                ? "Người dùng"
                : InviterDisplayName.Trim())}";

        /// <summary>Human-readable creation timestamp.</summary>
        public string CreatedAtText =>
            CreatedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    }

    private readonly IChatTransport _connection;

    public GroupInvitationsWindow(IChatTransport connection)
    {
        InitializeComponent();

        _connection = connection;

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);

        Loaded += async (_, _) => await LoadInvitationsAsync();
    }

    private async Task LoadInvitationsAsync()
    {
        InvitationsList.ItemsSource = null;
        StatusText.Text = "Đang tải lời mời vào nhóm...";

        try
        {
            Contracts.GroupsInvitationResult result =
                await _connection.ListGroupInvitationsAsync();

            if (!result.Success)
            {
                StatusText.Text = InvitationErrorToVietnamese(
                    result.ErrorCode, result.Message);
                return;
            }

            InvitationsList.ItemsSource = result.Items
                .Select(i => new InvitationRow(
                    i.InvitationId,
                    i.ConversationId,
                    i.GroupName,
                    i.InviterUsername,
                    i.CreatedAtUtc,
                    i.Status,
                    i.InviterDisplayName))
                .ToList();

            StatusText.Text = result.Items.Count == 0
                ? "Bạn không có lời mời vào nhóm nào."
                : $"Bạn có {result.Items.Count} lời mời vào nhóm.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không tải được lời mời vào nhóm. Vui lòng thử lại.";
        }
    }

    private async void AcceptButton_Click(
        object sender, RoutedEventArgs e)
    {
        await RespondAsync(sender, accept: true);
    }

    private async void DeclineButton_Click(
        object sender, RoutedEventArgs e)
    {
        await RespondAsync(sender, accept: false);
    }

    private async Task RespondAsync(object sender, bool accept)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not InvitationRow row)
        {
            return;
        }

        button.IsEnabled = false;
        StatusText.Text = accept
            ? $"Đang đồng ý lời mời vào nhóm {row.GroupName}..."
            : $"Đang từ chối lời mời vào nhóm {row.GroupName}...";

        try
        {
            Contracts.GroupsInvitationResult result =
                await _connection.RespondToGroupInvitationAsync(
                    row.InvitationId, accept);

            if (result.Success)
            {
                StatusText.Text = accept
                    ? "Bạn đã đồng ý lời mời. Đang chờ quản trị viên phê duyệt."
                    : $"Đã từ chối lời mời vào nhóm {row.GroupName}.";

                // Refresh so the answered invitation disappears from
                // the list (it is no longer INVITED server-side; the
                // row is preserved as history).
                await LoadInvitationsAsync();
            }
            else
            {
                StatusText.Text = InvitationErrorToVietnamese(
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
            StatusText.Text = "Không xử lý được lời mời. Vui lòng thử lại.";
            button.IsEnabled = true;
        }
    }

    /// <summary>Maps server error codes to clear Vietnamese feedback
    /// (same convention as FriendRequestsWindow).</summary>
    private static string InvitationErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        Contracts.GroupInvitationStatus.Unauthorized =>
            "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        Contracts.GroupInvitationStatus.GroupNotFound =>
            "Nhóm không còn tồn tại.",
        Contracts.GroupInvitationStatus.TargetNotFound =>
            "Không tìm thấy người dùng này.",
        Contracts.GroupInvitationStatus.SelfInvite =>
            "Bạn không thể tự mời chính mình.",
        Contracts.GroupInvitationStatus.AlreadyMember =>
            "Người này đã là thành viên của nhóm.",
        Contracts.GroupInvitationStatus.DuplicateInvitation =>
            "Đã có lời mời đang chờ cho người dùng này.",
        Contracts.GroupInvitationStatus.NotMember =>
            "Chỉ thành viên của nhóm mới có thể mời người khác.",
        Contracts.GroupInvitationStatus.InvitationNotFound =>
            "Lời mời này không còn tồn tại.",
        Contracts.GroupInvitationStatus.InvalidState =>
            "Lời mời này đã được xử lý trước đó.",
        Contracts.GroupInvitationStatus.InvalidRequest =>
            "Yêu cầu không hợp lệ. Vui lòng thử lại.",
        Contracts.GroupInvitationStatus.Unavailable =>
            "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
