using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>Row model for the ACTIVE ban list (approved ban
/// decision): avatar initial, display name, reason/banned-at detail
/// line and the ADMIN-only unban icon.</summary>
public sealed record GroupBanRow(
    string Username,
    string DisplayName,
    string? Reason,
    DateTimeOffset BannedAtUtc,
    bool CanBeUnbanned = false)
{
    public string Initial =>
        string.IsNullOrWhiteSpace(DisplayName)
            ? "?"
            : DisplayName.Trim()[..1].ToUpperInvariant();

    /// <summary>Detail line: the optional reason, else the banned-at
    /// date. The login username is never rendered (RULE 15).</summary>
    public string DetailLine
    {
        get
        {
            string when = BannedAtUtc.ToLocalTime()
                .ToString("dd/MM/yyyy HH:mm");

            return string.IsNullOrWhiteSpace(Reason)
                ? $"Bị chặn lúc {when}"
                : $"{Reason} — {when}";
        }
    }

    /// <summary>The unban (check) icon is shown ONLY when the viewer
    /// is the ADMIN of the group.</summary>
    public Visibility UnbanVisibility => CanBeUnbanned
        ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// Approved ban decision: the "Danh sách chặn" window. Lists the
/// group's ACTIVE bans (groups.list_bans — ACTIVE members only,
/// server-enforced) and lets the ADMIN lift a ban (groups.unban).
/// The target is NOT re-added as a member after unbanning — a fresh
/// add/invite is required.
/// </summary>
public partial class GroupBanListWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly long _conversationId;
    private readonly string _myUsername;

    /// <summary>Only the ADMIN sees the unban icon.</summary>
    private readonly string _viewerRole;

    private readonly ObservableCollection<GroupBanRow> _bans = new();

    /// <summary>Set when a ban or unban was committed so the host can
    /// refresh its member list / sidebar.</summary>
    public bool BansChanged { get; private set; }

    public GroupBanListWindow(
        IChatTransport connection,
        long conversationId,
        string myUsername,
        string viewerRole = "")
    {
        InitializeComponent();

        _connection = connection;
        _conversationId = conversationId;
        _myUsername = myUsername;
        _viewerRole = (viewerRole ?? "").Trim().ToUpperInvariant();

        BansList.ItemsSource = _bans;

        Loaded += async (_, _) => await LoadBansAsync();
    }

    private async Task LoadBansAsync()
    {
        StatusText.Visibility = Visibility.Collapsed;

        try
        {
            Contracts.GroupsListBansResult result =
                await _connection.ListGroupBansAsync(_conversationId);

            if (!result.Success)
            {
                _bans.Clear();
                ShowStatus(BanErrorToVietnamese(
                    result.ErrorCode, result.Message));
                return;
            }

            _bans.Clear();

            foreach (Contracts.GroupBanItem b in result.Bans)
            {
                _bans.Add(new GroupBanRow(
                    b.Username,
                    string.IsNullOrWhiteSpace(b.DisplayName)
                        ? b.Username
                        : b.DisplayName,
                    b.Reason,
                    b.BannedAtUtc,
                    _viewerRole == "ADMIN"));
            }

            if (_bans.Count == 0)
            {
                ShowStatus("Nhóm chưa chặn người dùng nào.");
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            ShowStatus("Không tải được danh sách chặn. Vui lòng thử lại.");
        }
    }

    /// <summary>Approved ban decision: the unban (check) icon on a
    /// ban row (ADMIN viewer only). Confirms, then calls groups.unban
    /// and refreshes the list.</summary>
    private async void UnbanButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not GroupBanRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"Bỏ chặn '{row.DisplayName}'? Người dùng này có thể được mời hoặc thêm vào nhóm trở lại.",
            "Bỏ chặn?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        button.IsEnabled = false;

        try
        {
            Contracts.GroupManagementResult result =
                await _connection.UnbanGroupMemberAsync(
                    _conversationId, row.Username);

            if (result.Success)
            {
                BansChanged = true;
                ShowStatus($"Đã bỏ chặn '{row.DisplayName}'.");
                await LoadBansAsync();
            }
            else
            {
                ShowStatus(BanErrorToVietnamese(
                    result.ErrorCode, result.Message));
                button.IsEnabled = true;
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            ShowStatus("Không thực hiện được thao tác. Vui lòng thử lại.");
            button.IsEnabled = true;
        }
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    /// <summary>Maps ban-flow error codes to Vietnamese.</summary>
    private static string BanErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        Contracts.GroupManagementStatus.Unauthorized =>
            "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        Contracts.GroupManagementStatus.GroupNotFound =>
            "Nhóm không còn tồn tại.",
        Contracts.GroupManagementStatus.NotMember =>
            "Bạn không phải thành viên đang hoạt động của nhóm này.",
        Contracts.GroupManagementStatus.NotAdmin =>
            "Chỉ trưởng nhóm mới có thể bỏ chặn.",
        Contracts.GroupManagementStatus.TargetNotFound =>
            "Người dùng không tồn tại.",
        Contracts.GroupBanStatus.NotBanned =>
            "Người dùng này không bị chặn.",
        Contracts.GroupManagementStatus.InvalidRequest =>
            "Yêu cầu không hợp lệ.",
        Contracts.GroupManagementStatus.Unavailable =>
            "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
