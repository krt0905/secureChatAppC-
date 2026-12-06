using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M4-T4 blocked-users dialog (P0 BLOCK-02/03). Lists the users the
/// caller has blocked (directional — the caller is always the
/// blocker) and lets them unblock after an explicit confirmation.
///
/// Unblocking only deletes the block row: accounts, profiles,
/// messages and conversation history are untouched, and no friendship
/// is restored (re-friending requires a new friend request).
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other windows.
/// </summary>
public partial class BlockedListWindow : Window
{
    /// <summary>Row model for the blocked list.</summary>
    public sealed record BlockedRow(
        string Username,
        string DisplayName,
        string? AvatarPath)
    {
        /// <summary>First letter shown in the avatar placeholder.</summary>
        public string Initial =>
            string.IsNullOrEmpty(Username) ? "?" : Username[..1].ToUpperInvariant();
    }

    private readonly IChatTransport _connection;

    public BlockedListWindow(IChatTransport connection)
    {
        InitializeComponent();

        _connection = connection;

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);

        Loaded += async (_, _) => await LoadBlockedAsync();
    }

    private async Task LoadBlockedAsync()
    {
        BlockedList.ItemsSource = null;
        StatusText.Text = "Đang tải danh sách chặn...";

        try
        {
            Contracts.BlocksResult result =
                await _connection.ListBlockedUsersAsync();

            if (!result.Success)
            {
                StatusText.Text = BlockErrorToVietnamese(
                    result.ErrorCode, result.Message);
                return;
            }

            BlockedList.ItemsSource = result.Blocked
                .Select(b => new BlockedRow(
                    b.Username, b.DisplayName, b.AvatarPath))
                .ToList();

            StatusText.Text = result.Blocked.Count == 0
                ? "Bạn chưa chặn ai."
                : $"Bạn đã chặn {result.Blocked.Count} người.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không tải được danh sách chặn. Vui lòng thử lại.";
        }
    }

    private async void UnblockButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not BlockedRow row ||
            string.IsNullOrWhiteSpace(row.Username))
        {
            return;
        }

        // Explicit confirmation before unblocking.
        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"Bạn có chắc muốn bỏ chặn {row.Username}?",
            "Bỏ chặn",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        button.IsEnabled = false;
        StatusText.Text = $"Đang bỏ chặn {row.Username}...";

        try
        {
            Contracts.BlocksResult result =
                await _connection.UnblockUserAsync(row.Username);

            if (result.Success)
            {
                StatusText.Text = $"Đã bỏ chặn {row.Username}.";

                // Refresh so the unblocked user disappears from the list.
                await LoadBlockedAsync();
            }
            else
            {
                StatusText.Text = BlockErrorToVietnamese(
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
            StatusText.Text = "Không bỏ chặn được. Vui lòng thử lại.";
            button.IsEnabled = true;
        }
    }

    private void CloseButton_Click(
        object sender, RoutedEventArgs e)
    {
        Close();
    }

    /// <summary>
    /// M4-T4: maps server error codes to clear Vietnamese feedback.
    /// </summary>
    private static string BlockErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "invalid_username" => "Tên đăng nhập không hợp lệ.",
        "self_block" => "Bạn không thể tự chặn chính mình.",
        "not_found" => "Người này không có trong danh sách chặn.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
