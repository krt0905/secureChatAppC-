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
/// M4-T2 incoming friend-requests dialog (P0 FRIEND-03/04). Lists the
/// caller's pending incoming requests and lets the receiver explicitly
/// Accept or Reject each one — the server never auto-accepts, and only
/// the intended receiver may respond (enforced server-side).
///
/// Theming: only semantic DynamicResource brushes are used, so the
/// window follows the runtime Dark/Light theme like the other windows.
/// </summary>
public partial class FriendRequestsWindow : Window
{
    /// <summary>Row model for the requests list.</summary>
    public sealed record RequestRow(
        long RequestId,
        string SenderUsername,
        string SenderDisplayName,
        DateTimeOffset CreatedAtUtc);

    private readonly IChatTransport _connection;

    public FriendRequestsWindow(IChatTransport connection)
    {
        InitializeComponent();

        _connection = connection;

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);

        Loaded += async (_, _) => await LoadRequestsAsync();
    }

    private async Task LoadRequestsAsync()
    {
        RequestsList.ItemsSource = null;
        StatusText.Text = "Đang tải lời mời kết bạn...";

        try
        {
            Contracts.FriendsResult result =
                await _connection.ListIncomingFriendRequestsAsync();

            if (!result.Success)
            {
                StatusText.Text = FriendErrorToVietnamese(
                    result.ErrorCode, result.Message);
                return;
            }

            RequestsList.ItemsSource = result.Items
                .Select(i => new RequestRow(
                    i.RequestId, i.SenderUsername,
                    i.SenderDisplayName, i.CreatedAtUtc))
                .ToList();

            StatusText.Text = result.Items.Count == 0
                ? "Bạn không có lời mời kết bạn nào."
                : $"Bạn có {result.Items.Count} lời mời kết bạn.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không tải được lời mời kết bạn. Vui lòng thử lại.";
        }
    }

    private async void AcceptButton_Click(
        object sender, RoutedEventArgs e)
    {
        await RespondAsync(sender, Contracts.FriendRequestActions.Accept);
    }

    private async void RejectButton_Click(
        object sender, RoutedEventArgs e)
    {
        await RespondAsync(sender, Contracts.FriendRequestActions.Reject);
    }

    private async Task RespondAsync(object sender, string action)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not RequestRow row)
        {
            return;
        }

        button.IsEnabled = false;
        StatusText.Text = action == Contracts.FriendRequestActions.Accept
            ? $"Đang chấp nhận lời mời từ {row.SenderUsername}..."
            : $"Đang từ chối lời mời từ {row.SenderUsername}...";

        try
        {
            Contracts.FriendsResult result =
                await _connection.RespondToFriendRequestAsync(
                    row.RequestId, action);

            if (result.Success)
            {
                StatusText.Text =
                    action == Contracts.FriendRequestActions.Accept
                        ? $"Đã chấp nhận. Bạn và {row.SenderUsername} giờ là bạn bè."
                        : $"Đã từ chối lời mời từ {row.SenderUsername}.";

                // Refresh so the answered request disappears from the
                // list (it is no longer PENDING server-side).
                await LoadRequestsAsync();
            }
            else
            {
                StatusText.Text = FriendErrorToVietnamese(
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

    /// <summary>
    /// M4-T2: maps server error codes to clear Vietnamese feedback.
    /// </summary>
    private static string FriendErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "not_found" => "Lời mời này không còn tồn tại.",
        "forbidden" => "Chỉ người nhận lời mời mới có thể phản hồi.",
        "not_pending" => "Lời mời này đã được xử lý trước đó.",
        "already_friends" => "Hai người đã là bạn bè.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
