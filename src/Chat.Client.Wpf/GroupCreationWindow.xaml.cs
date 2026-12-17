using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M5-T1 group creation dialog (P0 GROUP-01), redesigned in Round 5
/// (issue 2) into ONE form: group name + member search + selected
/// members are visible simultaneously. The group is created ONLY
/// when the user clicks "Tạo nhóm" — opening the window, searching
/// or selecting members never creates anything (Cancel creates
/// nothing either).
///
/// Creation semantics (Round 5): one logical groups.create request
/// carries the name AND the selected usernames; the server resolves
/// every username, validates the list (no duplicates, no self,
/// MaxMembers=50 including the creator) and inserts the conversation
/// + ALL memberships in ONE transaction. No invitation, no approval;
/// a creator-only group (empty selection) remains valid.
///
/// Identity: rows are keyed by the STABLE account username — display
/// names are display metadata only, never identity.
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other
/// windows.
/// </summary>
public partial class GroupCreationWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly string _myUsername;

    /// <summary>Set after a successful creation so the caller
    /// (ChatWindow) can refresh the sidebar and open the new
    /// group.</summary>
    public long? CreatedConversationId { get; private set; }

    /// <summary>The CANONICAL group name returned by the server in
    /// the successful create ACK (the persisted, trimmed name). The
    /// caller uses it to render the sidebar row and the workspace
    /// title immediately — never the textbox value and never a
    /// placeholder. Null when the ACK did not carry a usable name.</summary>
    public string? CreatedGroupName { get; private set; }

    /// <summary>Selected members (SECTION C). Keyed by the stable
    /// account username; display names are display metadata.</summary>
    private readonly ObservableCollection<SelectedMemberRow> _selected = new();

    /// <summary>True while a creation request is in flight — the
    /// Create button stays disabled so a double submission cannot
    /// create two groups.</summary>
    private bool _creating;

    public GroupCreationWindow(IChatTransport connection, string myUsername)
    {
        InitializeComponent();

        _connection = connection;
        _myUsername = myUsername;

        SelectedMembersList.ItemsSource = _selected;

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);

        Loaded += (_, _) => GroupNameBox.Focus();
    }

    private async void CreateGroupButton_Click(
        object sender, RoutedEventArgs e)
    {
        await CreateGroupAsync();
    }

    // ------------------------------------------------------------------
    // ------------------------------------------------------------------
    // SECTION B: member search (never creates anything)
    // ------------------------------------------------------------------

    /// <summary>Row model for the search results (SECTION B).
    /// Username is carried for INTERNAL identity only (selection
    /// dedup, group creation payload) — it is never rendered
    /// (R7.2-02).</summary>
    public sealed record InviteSearchRow(
        string Username,
        string DisplayName)
    {
        /// <summary>First letter shown in the avatar placeholder —
        /// derived from the DISPLAY NAME so the username never leaks
        /// through the initial (R7.2-02).</summary>
        public string Initial =>
            string.IsNullOrWhiteSpace(DisplayName)
                ? "?"
                : DisplayName.Trim()[..1].ToUpperInvariant();

        /// <summary>Safe display label: the Display Name, falling back
        /// to a neutral placeholder when empty — NEVER the username
        /// (approved product policy, R7.2-02).</summary>
        public string DisplayLabel =>
            string.IsNullOrWhiteSpace(DisplayName)
                ? "(không có tên hiển thị)"
                : DisplayName.Trim();
    }

    /// <summary>Row model for the selected-members list (SECTION C).
    /// Username is the stable internal identifier; DisplayLabel is
    /// the only rendered text (R7.2-02).</summary>
    public sealed record SelectedMemberRow(
        string Username,
        string DisplayName)
    {
        public string DisplayLabel =>
            string.IsNullOrWhiteSpace(DisplayName)
                ? "(không có tên hiển thị)"
                : DisplayName.Trim();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SearchUsersAsync();
        }
    }

    private async void SearchUsersButton_Click(
        object sender, RoutedEventArgs e)
    {
        await SearchUsersAsync();
    }

    /// <summary>Searches ACTUAL server accounts via users.search
    /// (partial match on username or display name; the server excludes
    /// the requesting user). Results are display-only — selecting a
    /// member never creates a group.</summary>
    private async Task SearchUsersAsync()
    {
        string query = SearchBox.Text.Trim();

        if (query.Length == 0)
        {
            ShowSearchStatus("Nhập một phần tên đăng nhập hoặc tên hiển thị để tìm.");
            SearchResultsList.ItemsSource = null;
            SearchResultsList.Visibility = Visibility.Collapsed;
            return;
        }

        SearchUsersButton.IsEnabled = false;
        ShowSearchStatus("Đang tìm kiếm...");

        try
        {
            Contracts.UsersSearchResult result =
                await _connection.SearchUsersAsync(query);

            if (!result.Success)
            {
                SearchResultsList.ItemsSource = null;
                SearchResultsList.Visibility = Visibility.Collapsed;
                ShowSearchStatus(result.Message);
                return;
            }

            SearchResultsList.ItemsSource = result.Users
                .Select(u => new InviteSearchRow(u.Username, u.DisplayName))
                .ToList();

            if (result.Users.Count == 0)
            {
                SearchResultsList.Visibility = Visibility.Collapsed;
                ShowSearchStatus("Không tìm thấy người dùng nào phù hợp.");
            }
            else
            {
                SearchResultsList.Visibility = Visibility.Visible;
                ShowSearchStatus(
                    $"Tìm thấy {result.Users.Count} người dùng. Nhấn \"Thêm\" để chọn.");
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            SearchResultsList.ItemsSource = null;
            SearchResultsList.Visibility = Visibility.Collapsed;
            ShowSearchStatus("Không thực hiện được tìm kiếm. Vui lòng thử lại.");
        }
        finally
        {
            SearchUsersButton.IsEnabled = _connection.IsConnected;
        }
    }

    private void ShowSearchStatus(string text)
    {
        SearchStatusText.Text = text;
        SearchStatusText.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------------------------
    // SECTION C: selected members (add / remove, no server calls)
    // ------------------------------------------------------------------

    /// <summary>Adds the clicked search-result row to the selected
    /// list. Purely local — no group is created, no server call is
    /// made. Self-selection and duplicates are rejected here (the
    /// server re-validates both).</summary>
    private void AddRowButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not InviteSearchRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        // Stable identity: the USERNAME, never the display name.
        string username = row.Username.Trim();

        if (string.Equals(username, _myUsername, StringComparison.OrdinalIgnoreCase))
        {
            ShowSearchStatus("Bạn không thể thêm chính mình vào nhóm.");
            return;
        }

        if (_selected.Any(m => string.Equals(
                m.Username, username, StringComparison.OrdinalIgnoreCase)))
        {
            ShowSearchStatus("Người dùng này đã có trong danh sách đã chọn.");
            return;
        }

        _selected.Add(new SelectedMemberRow(username, row.DisplayName));
        ShowSearchStatus($"Đã chọn {row.DisplayLabel} ({_selected.Count} thành viên).");
    }

    /// <summary>Removes the clicked row from the selected list (purely
    /// local — the selection is preserved while searching).</summary>
    private void RemoveSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not SelectedMemberRow row)
        {
            return;
        }

        SelectedMemberRow? match = _selected.FirstOrDefault(m =>
            string.Equals(m.Username, row.Username, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
            _selected.Remove(match);
    }

    private async Task CreateGroupAsync()
    {
        if (_creating)
            return;

        string name = GroupNameBox.Text.Trim();

        if (name.Length == 0)
        {
            StatusText.Text = "Vui lòng nhập tên nhóm.";
            return;
        }

        // Disable Create during submission — a duplicate click must
        // never create two groups.
        _creating = true;
        CreateGroupButton.IsEnabled = false;
        StatusText.Text = "Đang tạo nhóm...";

        try
        {
            // One logical request: name + selected usernames. An
            // empty selection creates a valid creator-only group.
            List<string> members = _selected
                .Select(m => m.Username)
                .ToList();

            Contracts.GroupsCreateResult result =
                await _connection.CreateGroupWithMembersAsync(name, members);

            if (result.Success)
            {
                // The server has ALREADY committed the group (the ACK
                // is sent only after the DB commit).
                CreatedConversationId = result.ConversationId;
                CreatedGroupName = string.IsNullOrWhiteSpace(result.GroupName)
                    ? null
                    : result.GroupName;
                StatusText.Text = $"Đã tạo nhóm \"{result.GroupName}\".";
                Close();
            }
            else
            {
                StatusText.Text = GroupErrorToVietnamese(
                    result.ErrorCode, result.Message);
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không tạo được nhóm. Vui lòng thử lại.";
        }
        finally
        {
            _creating = false;
            CreateGroupButton.IsEnabled = true;
        }
    }

    /// <summary>Maps server error codes to Vietnamese feedback
    /// (including the Round 5 member-validation codes).</summary>
    private static string GroupErrorToVietnamese(
        string errorCode, string serverMessage)
    {
        return errorCode switch
        {
            Contracts.GroupStatus.Unauthorized =>
                "Bạn cần đăng nhập để tạo nhóm.",
            Contracts.GroupStatus.InvalidName =>
                "Tên nhóm phải từ 1 đến 100 ký tự.",
            Contracts.GroupStatus.InvalidRequest =>
                "Yêu cầu không hợp lệ. Vui lòng thử lại.",
            Contracts.GroupStatus.MemberNotFound =>
                serverMessage,
            Contracts.GroupStatus.InvalidMembers =>
                serverMessage,
            _ => $"Không tạo được nhóm. Vui lòng thử lại. ({serverMessage})"
        };
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        // Cancel: closes the window without creating anything —
        // CreatedConversationId stays null and no request was sent.
        Close();
    }
}
