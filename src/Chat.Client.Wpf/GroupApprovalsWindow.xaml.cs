using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M5-T3 admin approval dialog (P0 GROUP-01 workflow). Lists the
/// WAITING_APPROVAL invitations of groups where the caller is an
/// ACTIVE ADMIN and lets them Approve (creates the MEMBER membership
/// server-side, max 50 active members enforced) or Reject each one —
/// only an active admin may review (enforced server-side). The
/// Share-All-History checkbox is the admin's history-sharing choice
/// applied to the next approval (M5-T3-D02: history_access_from =
/// group created_at when checked, else the membership's joined_at).
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other
/// windows. No existing window is rewritten.
/// </summary>
public partial class GroupApprovalsWindow : Window
{
    /// <summary>Row model for the approvals list.</summary>
    public sealed record ApprovalRow(
        long InvitationId,
        long ConversationId,
        string GroupName,
        string InvitedUsername,
        string InviterUsername,
        DateTimeOffset CreatedAtUtc,
        string InvitedDisplayName = "",
        string InviterDisplayName = "")
    {
        /// <summary>Username privacy (P0): presentation labels use the
        /// display names (neutral fallback) — never the login
        /// usernames.</summary>
        private string InvitedLabel =>
            string.IsNullOrWhiteSpace(InvitedDisplayName)
                ? "Người dùng"
                : InvitedDisplayName.Trim();

        private string InviterLabel =>
            string.IsNullOrWhiteSpace(InviterDisplayName)
                ? "Người dùng"
                : InviterDisplayName.Trim();

        /// <summary>Human-readable invited-user line.</summary>
        public string InvitedText => $"Thành viên mới: {InvitedLabel}";

        /// <summary>Human-readable inviter line.</summary>
        public string InviterText => $"Mời bởi: {InviterLabel}";

        /// <summary>Human-readable creation timestamp.</summary>
        public string CreatedAtText =>
            CreatedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    }

    private readonly IChatTransport _connection;

    public GroupApprovalsWindow(IChatTransport connection)
    {
        InitializeComponent();

        _connection = connection;

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);

        Loaded += async (_, _) => await LoadApprovalsAsync();
    }

    private async Task LoadApprovalsAsync()
    {
        ApprovalsList.ItemsSource = null;
        StatusText.Text = "Đang tải danh sách phê duyệt...";

        try
        {
            Contracts.GroupsApprovalResult result =
                await _connection.ListGroupApprovalsAsync();

            if (!result.Success)
            {
                StatusText.Text = ApprovalErrorToVietnamese(
                    result.ErrorCode, result.Message);
                return;
            }

            ApprovalsList.ItemsSource = result.Items
                .Select(a => new ApprovalRow(
                    a.InvitationId,
                    a.ConversationId,
                    a.GroupName,
                    a.InvitedUsername,
                    a.InviterUsername,
                    a.CreatedAtUtc,
                    a.InvitedDisplayName,
                    a.InviterDisplayName))
                .ToList();

            StatusText.Text = result.Items.Count == 0
                ? "Bạn không có lời mời nào cần phê duyệt."
                : $"Có {result.Items.Count} lời mời đang chờ phê duyệt.";
        }
        catch (Exception)
        {
            StatusText.Text = "Không thể tải danh sách phê duyệt. Vui lòng thử lại.";
        }
    }

    private async void ApproveButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is ApprovalRow row)
        {
            await ReviewAsync(button, row, approve: true);
        }
    }

    private async void RejectButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is ApprovalRow row)
        {
            await ReviewAsync(button, row, approve: false);
        }
    }

    private async Task ReviewAsync(Button button, ApprovalRow row, bool approve)
    {
        button.IsEnabled = false;
        StatusText.Text = approve
            ? $"Đang duyệt lời mời vào nhóm {row.GroupName}..."
            : $"Đang từ chối lời mời vào nhóm {row.GroupName}...";

        try
        {
            // The checkbox state is read at review time — it applies
            // to the approval being sent (ignored by the server on
            // rejection).
            bool shareAllHistory = ShareAllHistoryCheckBox.IsChecked == true;

            Contracts.GroupsApprovalResult result =
                await _connection.ReviewGroupInvitationAsync(
                    row.InvitationId, approve, shareAllHistory);

            if (!result.Success)
            {
                StatusText.Text = ApprovalErrorToVietnamese(
                    result.ErrorCode, result.Message);
                button.IsEnabled = true;
                return;
            }

            StatusText.Text = approve
                ? $"Đã duyệt thành viên mới vào nhóm {row.GroupName}."
                : $"Đã từ chối lời mời vào nhóm {row.GroupName}.";

            // Reload so the reviewed row disappears from the queue.
            await LoadApprovalsAsync();
        }
        catch (Exception)
        {
            StatusText.Text = "Không thể xử lý phê duyệt. Vui lòng thử lại.";
            button.IsEnabled = true;
        }
    }

    /// <summary>Maps server error codes to clear Vietnamese
    /// feedback; unknown codes fall back to the server message.</summary>
    private static string ApprovalErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        Contracts.GroupApprovalStatus.Unauthorized
            => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
        Contracts.GroupApprovalStatus.GroupNotFound
            => "Nhóm không tồn tại hoặc đã bị xóa.",
        Contracts.GroupApprovalStatus.NotAdmin
            => "Chỉ quản trị viên của nhóm mới có thể phê duyệt lời mời.",
        Contracts.GroupApprovalStatus.InvitationNotFound
            => "Không tìm thấy lời mời.",
        Contracts.GroupApprovalStatus.InvalidState
            => "Lời mời này đã được xử lý trước đó.",
        Contracts.GroupApprovalStatus.AlreadyMember
            => "Người này đã là thành viên của nhóm.",
        Contracts.GroupApprovalStatus.GroupFull
            => "Nhóm đã đủ 50 thành viên, không thể thêm thành viên mới.",
        Contracts.GroupApprovalStatus.InvalidRequest
            => "Yêu cầu không hợp lệ.",
        Contracts.GroupApprovalStatus.Unavailable
            => "Máy chủ tạm thời không khả dụng. Vui lòng thử lại.",
        _ => serverMessage
    };
}
