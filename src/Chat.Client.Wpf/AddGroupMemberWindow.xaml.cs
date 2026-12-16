using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>Row model for the Add Member search results (Round 4):
/// each row carries its own Add button state so feedback is
/// row-specific (self rows and existing members are disabled).</summary>
public sealed class AddMemberRow
{
    public string Username { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool IsSelf { get; init; }
    public bool IsExistingMember { get; init; }

    /// <summary>First letter shown in the avatar placeholder —
    /// derived from the DISPLAY NAME so the username never leaks
    /// through the initial (R7.2-02).</summary>
    public string Initial =>
        string.IsNullOrWhiteSpace(DisplayName)
            ? "?"
            : DisplayName.Trim()[..1].ToUpperInvariant();

    /// <summary>Safe display label: the Display Name, falling back to
    /// a neutral placeholder when empty — NEVER the username
    /// (approved product policy, R7.2-02).</summary>
    public string DisplayLabel =>
        string.IsNullOrWhiteSpace(DisplayName)
            ? "(không có tên hiển thị)"
            : DisplayName.Trim();

    public bool CanAdd => !IsSelf && !IsExistingMember;

    public string AddButtonText => IsSelf
        ? "Bạn"
        : IsExistingMember ? "Đã trong nhóm" : "Thêm";
}

/// <summary>
/// Round 4: the "Thêm thành viên" window. Searches users by a partial
/// username or display name (users.search) and adds the selected user
/// DIRECTLY into the group via groups.add_member — no invitation, no
/// admin approval. The caller must be an ACTIVE member (server
/// enforced); the target becomes an ACTIVE MEMBER immediately.
/// </summary>
public partial class AddGroupMemberWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly long _conversationId;
    private readonly string _myUsername;

    private readonly ObservableCollection<AddMemberRow> _rows = new();

    /// <summary>True when at least one member was added during this
    /// dialog's lifetime (the opener refreshes on true).</summary>
    public bool MemberAdded { get; private set; }

    public AddGroupMemberWindow(
        IChatTransport connection,
        long conversationId,
        string myUsername)
    {
        InitializeComponent();

        _connection = connection;
        _conversationId = conversationId;
        _myUsername = myUsername;

        ResultsList.ItemsSource = _rows;

        Loaded += (_, _) => SearchBox.Focus();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SearchAsync();
        }
    }

    private void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SearchAsync();
    }

    private async Task SearchAsync()
    {
        string query = SearchBox.Text.Trim();

        if (query.Length == 0)
        {
            ShowStatus("Nhập một phần tên đăng nhập hoặc tên hiển thị để tìm.");
            _rows.Clear();
            return;
        }

        SearchButton.IsEnabled = false;
        ShowStatus("Đang tìm kiếm...");

        try
        {
            Contracts.UsersSearchResult result =
                await _connection.SearchUsersAsync(query);

            if (!result.Success)
            {
                _rows.Clear();
                ShowStatus(result.Message);
                return;
            }

            _rows.Clear();

            foreach (Contracts.UsersSearchItem u in result.Users)
            {
                _rows.Add(new AddMemberRow
                {
                    Username = u.Username,
                    // R7.3-01: neutral fallback — the login username is
                    // never rendered as the display name.
                    DisplayName = string.IsNullOrWhiteSpace(u.DisplayName)
                        ? "(không có tên hiển thị)"
                        : u.DisplayName,
                    IsSelf = string.Equals(
                        u.Username, _myUsername, StringComparison.Ordinal)
                });
            }

            if (_rows.Count == 0)
            {
                ShowStatus("Không tìm thấy người dùng nào phù hợp.");
            }
            else
            {
                StatusText.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            ShowStatus("Không tìm được người dùng. Vui lòng thử lại.");
        }
        finally
        {
            SearchButton.IsEnabled = true;
        }
    }

    private async void AddRowButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not AddMemberRow row)
        {
            return;
        }

        if (!row.CanAdd)
            return;

        // Disable only the clicked row's button while the request is
        // pending so other rows stay usable.
        button.IsEnabled = false;
        ShowStatus($"Đang thêm {row.DisplayLabel} vào nhóm...");

        try
        {
            Contracts.GroupsAddMemberResult result =
                await _connection.AddGroupMemberAsync(
                    _conversationId, row.Username);

            if (result.Success)
            {
                MemberAdded = true;
                ShowStatus($"Đã thêm {row.DisplayLabel} vào nhóm.");

                // Row-specific feedback: the added row can no longer
                // be added again.
                int index = _rows.IndexOf(
                    _rows.First(r => r.Username == row.Username));

                if (index >= 0)
                {
                    _rows[index] = new AddMemberRow
                    {
                        Username = row.Username,
                        DisplayName = row.DisplayName,
                        IsSelf = row.IsSelf,
                        IsExistingMember = true
                    };
                }
            }
            else
            {
                ShowStatus(AddErrorToVietnamese(
                    result.ErrorCode, result.Message));

                // Re-enable the row unless the server says the user is
                // already a member (then mark the row accordingly).
                if (result.ErrorCode ==
                    Contracts.GroupAddMemberStatus.AlreadyMember)
                {
                    int index = _rows.IndexOf(
                        _rows.First(r => r.Username == row.Username));

                    if (index >= 0)
                    {
                        _rows[index] = new AddMemberRow
                        {
                            Username = row.Username,
                            DisplayName = row.DisplayName,
                            IsSelf = row.IsSelf,
                            IsExistingMember = true
                        };
                    }
                }
                else
                {
                    button.IsEnabled = true;
                }
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            ShowStatus("Không thêm được thành viên. Vui lòng thử lại.");
            button.IsEnabled = true;
        }
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    /// <summary>Maps groups.add_member error codes to Vietnamese.</summary>
    private static string AddErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        Contracts.GroupAddMemberStatus.Unauthorized =>
            "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        Contracts.GroupAddMemberStatus.GroupNotFound =>
            "Nhóm không còn tồn tại.",
        Contracts.GroupAddMemberStatus.NotMember =>
            "Chỉ thành viên đang hoạt động của nhóm mới có thể thêm người.",
        Contracts.GroupAddMemberStatus.TargetNotFound =>
            "Không tìm thấy người dùng này.",
        Contracts.GroupAddMemberStatus.SelfAdd =>
            "Bạn không thể tự thêm chính mình.",
        Contracts.GroupAddMemberStatus.AlreadyMember =>
            "Người này đã là thành viên của nhóm.",
        Contracts.GroupAddMemberStatus.GroupFull =>
            "Nhóm đã đạt số lượng thành viên tối đa (50).",
        Contracts.GroupAddMemberStatus.InvalidRequest =>
            "Yêu cầu không hợp lệ. Vui lòng thử lại.",
        Contracts.GroupAddMemberStatus.Unavailable =>
            "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
