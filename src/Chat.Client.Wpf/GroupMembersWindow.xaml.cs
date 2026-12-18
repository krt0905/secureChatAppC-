using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>Row model for the ACTIVE member list (Round 4 View
/// Members window): avatar initial, online dot, display name and the
/// presence detail line. The ADMIN is marked with a small gold key
/// icon — no textual role badge is rendered and the login username
/// is never shown.</summary>
public sealed record GroupMemberRow(
    string Username,
    string DisplayName,
    string Role,
    bool Online,
    bool CanBeRemoved = false,
    bool CanBeBanned = false)
{
    public string Initial =>
        string.IsNullOrWhiteSpace(DisplayName)
            ? "?"
            : DisplayName.Trim()[..1].ToUpperInvariant();

    /// <summary>R7.3-01: the detail line shows presence only — the
    /// login username is never rendered.</summary>
    public string DetailLine => Online
        ? "Đang hoạt động"
        : "Ngoại tuyến";

    /// <summary>Group-management UI refinement: the gold key icon is
    /// shown ONLY for the ADMIN row; MEMBER rows render no role
    /// icon.</summary>
    public Visibility AdminKeyVisibility =>
        Role == "ADMIN" ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Presence dot color: green when online, gray when
    /// offline (frozen brushes — independent of the theme).</summary>
    public Brush PresenceBrush => Online
        ? FrozenSuccessBrush()
        : FrozenMutedBrush();

    /// <summary>GROUP CHAT UI REDESIGN: the trash icon at the far
    /// right is shown ONLY when the viewer is the ADMIN and the row
    /// is an eligible MEMBER (never the ADMIN row, never the
    /// viewer's own row).</summary>
    public Visibility RemoveVisibility => CanBeRemoved
        ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Approved ban decision: the ban (no-entry) icon is
    /// shown under the same eligibility rules as the remove icon —
    /// ADMIN viewer, MEMBER row, never the viewer's own row.</summary>
    public Visibility BanVisibility => CanBeBanned
        ? Visibility.Visible : Visibility.Collapsed;

    private static Brush FrozenSuccessBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x2E, 0xCC, 0x71));
        brush.Freeze();
        return brush;
    }

    private static Brush FrozenMutedBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// Round 4: the "Thành viên nhóm" window. Shows the group name at the
/// top, a scrollable ACTIVE member list (username, display name,
/// avatar placeholder, role, online flag) and a bottom "+" button
/// (tooltip "Thêm thành viên") that opens the direct Add Member
/// window. Data comes from groups.members — only an ACTIVE member of
/// the group may list it (server-enforced).
/// </summary>
public partial class GroupMembersWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly long _conversationId;
    private readonly string _myUsername;

    /// <summary>GROUP CHAT UI REDESIGN: the viewer's role in this
    /// group ("ADMIN" / "MEMBER"). Only an ADMIN sees the remove
    /// (trash) icon on eligible MEMBER rows.</summary>
    private readonly string _viewerRole;

    private readonly ObservableCollection<GroupMemberRow> _members = new();

    /// <summary>Raised after a member was added so the host can
    /// refresh its sidebar.</summary>
    public event EventHandler? MembersChanged;

    public GroupMembersWindow(
        IChatTransport connection,
        long conversationId,
        string groupName,
        string myUsername,
        string viewerRole = "")
    {
        InitializeComponent();

        _connection = connection;
        _conversationId = conversationId;
        _myUsername = myUsername;
        _viewerRole = (viewerRole ?? "").Trim().ToUpperInvariant();

        GroupTitleText.Text = string.IsNullOrWhiteSpace(groupName)
            ? "Thành viên nhóm"
            : $"Nhóm: {groupName}";

        MembersList.ItemsSource = _members;

        Loaded += async (_, _) => await LoadMembersAsync();
    }

    private async Task LoadMembersAsync()
    {
        StatusText.Visibility = Visibility.Collapsed;
        AddMemberButton.IsEnabled = false;

        try
        {
            Contracts.GroupsMembersResult result =
                await _connection.ListGroupMembersAsync(_conversationId);

            if (!result.Success)
            {
                _members.Clear();
                ShowStatus(MemberErrorToVietnamese(
                    result.ErrorCode, result.Message));
                return;
            }

            _members.Clear();

            foreach (Contracts.GroupMemberItem m in result.Members)
            {
                // GROUP CHAT UI REDESIGN: an ADMIN sees a remove icon
                // on every MEMBER row except their own. The ADMIN row
                // and the viewer's own row are never removable.
                bool canBeRemoved =
                    _viewerRole == "ADMIN" &&
                    m.Role != "ADMIN" &&
                    !string.Equals(
                        m.Username, _myUsername,
                        StringComparison.OrdinalIgnoreCase);

                _members.Add(new GroupMemberRow(
                    m.Username,
                    string.IsNullOrWhiteSpace(m.DisplayName)
                        ? m.Username
                        : m.DisplayName,
                    m.Role,
                    m.Online,
                    canBeRemoved,
                    canBeRemoved));
            }

            if (_members.Count == 0)
            {
                ShowStatus("Nhóm chưa có thành viên nào.");
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            ShowStatus("Không tải được danh sách thành viên. Vui lòng thử lại.");
        }
        finally
        {
            AddMemberButton.IsEnabled = _connection.IsConnected;
        }
    }

    private void AddMemberButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new AddGroupMemberWindow(
            _connection, _conversationId, _myUsername)
        {
            Owner = this
        };

        bool? dialogResult = window.ShowDialog();

        if (dialogResult == true && window.MemberAdded)
        {
            // Refresh the list so the new member appears immediately;
            // notify the host so the sidebar stays in sync.
            _ = LoadMembersAsync();
            MembersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    /// <summary>Approved ban decision: the ban (no-entry) icon on an
    /// eligible MEMBER row (ADMIN viewer only). Confirms, then calls
    /// groups.ban, refreshes the list and notifies the host.</summary>
    private async void BanMemberButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not GroupMemberRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"Người dùng này sẽ bị xóa khỏi nhóm và không thể được thêm lại cho đến khi trưởng nhóm bỏ chặn.\n\nChặn '{row.DisplayName}' khỏi nhóm?",
            "Chặn khỏi nhóm?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
            return;

        button.IsEnabled = false;

        try
        {
            Contracts.GroupManagementResult result =
                await _connection.BanGroupMemberAsync(
                    _conversationId, row.Username);

            if (result.Success)
            {
                ShowStatus($"Đã chặn '{row.DisplayName}' khỏi nhóm.");
                await LoadMembersAsync();
                MembersChanged?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                ShowStatus(MemberErrorToVietnamese(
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

    /// <summary>Approved ban decision: opens the ban-list window
    /// ("Danh sách chặn").</summary>
    private void BanListButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new GroupBanListWindow(
            _connection, _conversationId, _myUsername, _viewerRole)
        {
            Owner = this
        };

        window.ShowDialog();

        // A ban or unban in the ban-list window may have changed the
        // ACTIVE member set — refresh and notify the host.
        if (window.BansChanged)
        {
            _ = LoadMembersAsync();
            MembersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>GROUP CHAT UI REDESIGN: the trash icon on an eligible
    /// MEMBER row (ADMIN viewer only). Confirms, then reuses the
    /// existing groups.remove_member call, refreshes the list and
    /// notifies the host so the header member count stays in sync.</summary>
    private async void RemoveMemberButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not GroupMemberRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"Bạn có chắc muốn loại '{row.DisplayName}' khỏi nhóm không?",
            "Loại thành viên",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        button.IsEnabled = false;

        try
        {
            Contracts.GroupManagementResult result =
                await _connection.RemoveGroupMemberAsync(
                    _conversationId, row.Username);

            if (result.Success)
            {
                ShowStatus($"Đã loại '{row.DisplayName}' khỏi nhóm.");
                await LoadMembersAsync();
                MembersChanged?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                ShowStatus(MemberErrorToVietnamese(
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

    /// <summary>Maps groups.members error codes to Vietnamese.</summary>
    private static string MemberErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        Contracts.GroupAddMemberStatus.Unauthorized =>
            "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        Contracts.GroupAddMemberStatus.GroupNotFound =>
            "Nhóm không còn tồn tại.",
        Contracts.GroupAddMemberStatus.NotMember =>
            "Bạn không phải thành viên đang hoạt động của nhóm này.",
        Contracts.GroupAddMemberStatus.InvalidRequest =>
            "Yêu cầu không hợp lệ.",
        Contracts.GroupAddMemberStatus.Unavailable =>
            "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
