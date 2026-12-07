using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M5-T1 group creation dialog (P0 GROUP-01). Minimal UI: enter a
/// group name, create, and show success/error feedback. The creator
/// resolves server-side from the authenticated identity and becomes
/// the group's ADMIN member; no other members are added (M5-T1
/// rule 10). Group messaging/invitations are M5-T2+ scope and are
/// intentionally NOT implemented here.
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other
/// windows. No existing UI is rewritten — the dialog is opened from
/// a new ChatWindow sidebar button.
/// </summary>
public partial class GroupCreationWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly string _myUsername;

    /// <summary>Set after a successful creation so the caller
    /// (ChatWindow) can react (e.g. refresh the conversation list in
    /// a later milestone).</summary>
    public long? CreatedConversationId { get; private set; }

    public GroupCreationWindow(IChatTransport connection, string myUsername)
    {
        InitializeComponent();

        _connection = connection;
        _myUsername = myUsername;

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

    private void GroupNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = CreateGroupAsync();
        }
    }

    private async Task CreateGroupAsync()
    {
        string name = GroupNameBox.Text.Trim();

        if (name.Length == 0)
        {
            StatusText.Text = "Vui lòng nhập tên nhóm.";
            return;
        }

        CreateGroupButton.IsEnabled = false;
        StatusText.Text = "Đang tạo nhóm...";

        try
        {
            Contracts.GroupsCreateResult result =
                await _connection.CreateGroupAsync(name);

            if (result.Success)
            {
                CreatedConversationId = result.ConversationId;
                StatusText.Text = $"Đã tạo nhóm \"{result.GroupName}\".";
                GroupNameBox.Clear();
                GroupNameBox.Focus();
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
            CreateGroupButton.IsEnabled = true;
        }
    }

    /// <summary>Maps server error codes to Vietnamese feedback
    /// (same convention as ConversationListWindow).</summary>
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
            _ => $"Không tạo được nhóm. Vui lòng thử lại. ({serverMessage})"
        };
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
