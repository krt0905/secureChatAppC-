using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// Round 3 UI: the shared, embeddable conversation workspace
/// (features A/B/C/E). One control renders BOTH private and group
/// conversations; ChatWindow hosts it inline instead of opening
/// separate PrivateChatWindow / GroupChatWindow instances.
///
/// Feature B (shared history pipeline): resolve canonical
/// conversation id → load history → merge pending live messages →
/// render → enable composer. The status line doubles as the loading
/// indicator and error display; a stale-result guard (the
/// conversation token captured when a load starts) prevents an older
/// request from overwriting a newer conversation's list; every
/// render path dedups by message id.
///
/// Feature C (bubbles): ownership is decided by comparing the
/// message's sender username with the AUTHENTICATED account username
/// passed to <see cref="Configure"/> — never by display names.
///
/// Feature E (delete conversation): the header trash icon hides the
/// conversation for the CALLER only (conversations.hide); other
/// participants and the shared history are untouched.
/// </summary>
public partial class ConversationView : UserControl
{
    /// <summary>One rendered message. IsOwn drives the bubble
    /// alignment (feature C); AttachmentCard carries the inline
    /// preview for ATTACHMENT messages.</summary>
    public sealed record ConversationLine(
        long Id,
        string Text,
        bool IsOwn,
        bool IsAttachment = false,
        string HeaderText = "")
    {
        public AttachmentPreviewCard? AttachmentCard { get; init; }
    }

    /// <summary>Which conversation mode the control is configured
    /// for.</summary>
    public enum ConversationMode { Private, Group }

    /// <summary>M6-T2e: allowed attachment extensions (mirrors the
    /// server-side AttachmentTypePolicy allowlist).</summary>
    private static readonly string[] AllowedExtensions =
    {
        ".jpg", ".jpeg", ".png", ".webp", ".pdf",
        ".txt", ".docx", ".xlsx", ".pptx",
        ".mp4", ".mp3", ".wav"
    };

    private const string AttachmentDialogFilter =
        "Tất cả tệp được phép|*.jpg;*.jpeg;*.png;*.webp;*.pdf;*.txt;*.docx;*.xlsx;*.pptx;*.mp4;*.mp3;*.wav|Tất cả tệp|*.*";

    private readonly IChatTransport _connection;
    private readonly ObservableCollection<ConversationLine> _messages = new();
    private readonly HashSet<long> _knownMessageIds = new();

    private ConversationMode _mode = ConversationMode.Private;
    private string _myUsername = "";
    private string _otherUsername = "";
    private string _groupName = "";
    private long? _conversationId;

    private long? _oldestMessageId;
    private bool _hasMoreHistory = true;
    private bool _historyPending;

    /// <summary>Stale-result guard (feature B): incremented on every
    /// Configure; a history response captured an older token is
    /// discarded.</summary>
    private int _conversationToken;

    /// <summary>Raised after the caller-only delete (feature E)
    /// succeeds, so the host can refresh its sidebar and show the
    /// empty state.</summary>
    public event EventHandler? ConversationHidden;

    /// <summary>Round 4 feature D: the collapsible right sidebar
    /// (Ảnh / Tệp / Liên kết), hosted in SidebarHost.</summary>
    private readonly ConversationSidebar _sidebar;

    public ConversationView(IChatTransport connection)
    {
        InitializeComponent();

        _connection = connection;
        MessagesList.ItemsSource = _messages;
        MessagesList.MouseDoubleClick += MessagesList_MouseDoubleClick;

        // Round 4 feature D: the collapsible right sidebar (Ảnh / Tệp /
        // Liên kết). Instantiated in code-behind because it needs the
        // authorized attachment downloader; hosted in SidebarHost.
        // Round 5 issue 4: also receives the authorized SAVE flow used
        // by the file-row and image-overlay download buttons.
        _sidebar = new ConversationSidebar(
            DownloadAttachmentToTempFileAsync,
            DownloadAttachmentToDiskAsync);

        // Round 5 issue 5: the sidebar's Block / Delete options relay
        // to the existing confirmation + server-call flows. The
        // sidebar itself never performs the actions.
        _sidebar.BlockRequested += (_, _) => BlockButton_Click(this, new RoutedEventArgs());
        _sidebar.DeleteRequested += (_, _) => DeleteConversationButton_Click(this, new RoutedEventArgs());

        SidebarHost.Child = _sidebar;
    }

    /// <summary>Configures the control for one conversation. Private
    /// mode shows the block button; group mode shows the management
    /// row. A null conversationId means "nothing sent yet" — history
    /// loading is skipped until the first send resolves the id.</summary>
    public void Configure(
        ConversationMode mode,
        string myUsername,
        string title,
        long? conversationId,
        string otherUsername = "",
        string groupName = "")
    {
        _mode = mode;
        _myUsername = myUsername;
        _otherUsername = otherUsername;
        _groupName = groupName;
        _conversationId = conversationId;

        // Stale-result guard: invalidate any in-flight history load
        // from the previous conversation.
        _conversationToken++;

        _messages.Clear();
        _knownMessageIds.Clear();
        _oldestMessageId = null;
        _hasMoreHistory = true;
        _historyPending = false;

        // Round 4 feature D: clear stale sidebar data on every
        // conversation switch — the previous chat's images, files and
        // links must never leak into the new one.
        _sidebar.Clear();

        // Round 5 issue 3: a staged attachment belongs to the
        // conversation it was staged in — never carry it over.
        ClearPendingAttachment();
        _pendingOperationId = null;
        _sending = false;

        TitleText.Text = title;

        bool isPrivate = mode == ConversationMode.Private;

        // Round 5 issue 5: Block and Delete moved into the sidebar's
        // "TÙY CHỌN CUỘC TRÒ CHUYỆN" section. PRIVATE only — the
        // section (and the Block action) is NEVER shown for groups.
        _sidebar.ShowConversationOptions(isPrivate);

        ManagementRow.Visibility = isPrivate ? Visibility.Collapsed : Visibility.Visible;

        // Round 4: group header shows View Members + Leave Group icons;
        // private conversations never do (no block icon in groups).
        ViewMembersButton.Visibility = isPrivate
            ? Visibility.Collapsed : Visibility.Visible;
        LeaveGroupHeaderButton.Visibility = isPrivate
            ? Visibility.Collapsed : Visibility.Visible;

        StatusText.Text = "";
        HistoryButton.Content = "Tải tin nhắn cũ hơn";
        HistoryButton.Visibility = Visibility.Visible;
        SendButton.IsEnabled = _connection.IsConnected;
        AttachButton.IsEnabled = _connection.IsConnected;

        if (conversationId.HasValue)
        {
            _ = LoadHistoryAsync(older: false);
        }
        else
        {
            // Nothing ever sent in this private conversation: the
            // composer stays enabled so the first message can create
            // it; there is simply no history to load.
            _hasMoreHistory = false;
            HistoryButton.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>The conversation currently rendered (null when the
    /// first message has not been sent yet).</summary>
    public long? CurrentConversationId => _conversationId;

    // ------------------------------------------------------------------
    // Feature B: shared history pipeline
    // ------------------------------------------------------------------

    private async Task LoadHistoryAsync(bool older)
    {
        if (_historyPending)
            return;

        if (!_conversationId.HasValue)
        {
            _hasMoreHistory = false;
            // Round 4 feature C: an exhausted history hides the button
            // entirely — no disabled "Đã tải hết lịch sử" placeholder.
            HistoryButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (older && (!_hasMoreHistory || !_oldestMessageId.HasValue))
            return;

        int token = _conversationToken;
        _historyPending = true;
        HistoryButton.IsEnabled = false;

        // Round 4 feature C: hide the button while a page is loading —
        // this is the loading feedback AND the duplicate-request guard
        // (a hidden button cannot be clicked again).
        HistoryButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "Đang tải tin nhắn…";

        try
        {
            if (_mode == ConversationMode.Private)
            {
                Contracts.PrivateHistoryResult result = await _connection.GetPrivateHistoryAsync(
                    _conversationId.Value,
                    older ? _oldestMessageId : null,
                    limit: 50);

                if (token != _conversationToken)
                    return; // stale response for a previous conversation

                if (!result.Success)
                {
                    StatusText.Text = ErrorToVietnamese(result.ErrorCode, result.Message);
                    return;
                }

                MergeHistoryPage(
                    result.Messages
                        .Select(m => (Id: m.MessageId, Sender: m.SenderUsername,
                                      Text: m.Text, Type: m.MessageType,
                                      Created: m.CreatedAtUtc))
                        .ToList(),
                    older);
            }
            else
            {
                Contracts.GroupHistoryResult result = await _connection.GetGroupHistoryAsync(
                    _conversationId.Value,
                    older ? _oldestMessageId : null,
                    limit: 50);

                if (token != _conversationToken)
                    return; // stale response for a previous conversation

                if (!result.Success)
                {
                    StatusText.Text = ErrorToVietnamese(result.ErrorCode, result.Message);
                    return;
                }

                MergeHistoryPage(
                    result.Messages
                        .Select(m => (Id: m.MessageId, Sender: m.SenderUsername,
                                      Text: m.Text, Type: m.MessageType,
                                      Created: m.CreatedAtUtc))
                        .ToList(),
                    older);
            }

            StatusText.Text = "";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            if (token == _conversationToken)
                StatusText.Text = "Không tải được lịch sử. Vui lòng thử lại.";
        }
        finally
        {
            if (token == _conversationToken)
            {
                _historyPending = false;
                HistoryButton.IsEnabled =
                    _hasMoreHistory && _connection.IsConnected;

                // Round 4 feature C: the button reappears only when
                // more history remains; an exhausted history keeps it
                // hidden (no disabled placeholder).
                HistoryButton.Visibility = _hasMoreHistory
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
    }

    /// <summary>Shared page merge for both modes: maps rows to bubble
    /// lines (feature C), dedups by message id and inserts older pages
    /// at the top.</summary>
    private void MergeHistoryPage(
        List<(long Id, string Sender, string Text, string Type, DateTimeOffset Created)> page,
        bool older)
    {
        var lines = page
            .Select(m =>
            {
                bool isAttachment = m.Type == "ATTACHMENT";
                string rendered = isAttachment ? $"📎 {m.Text}" : m.Text;
                bool isOwn = string.Equals(
                    m.Sender, _myUsername, StringComparison.Ordinal);

                string header = isOwn
                    ? m.Created.ToLocalTime().ToString("HH:mm")
                    : $"{m.Sender} · {m.Created.ToLocalTime().ToString("HH:mm")}";

                return new ConversationLine(
                    m.Id, rendered, isOwn, isAttachment, header)
                {
                    AttachmentCard = isAttachment
                        ? CreateAttachmentCard(m.Id, m.Text)
                        : null,
                };
            })
            .ToList();

        if (!older)
        {
            foreach (ConversationLine line in lines)
            {
                if (_knownMessageIds.Add(line.Id))
                    _messages.Add(line);
            }

            if (_messages.Count > 0)
                MessagesList.ScrollIntoView(_messages[^1]);
        }
        else
        {
            // Server returns each page oldest → newest; insert the
            // older page at the top of the list.
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                ConversationLine line = lines[i];

                if (_knownMessageIds.Add(line.Id))
                    _messages.Insert(0, line);
            }
        }

        long? pageOldestId = page.Count > 0
            ? page.Min(m => m.Id)
            : null;

        if (pageOldestId.HasValue &&
            (!_oldestMessageId.HasValue ||
             pageOldestId.Value < _oldestMessageId.Value))
        {
            _oldestMessageId = pageOldestId.Value;
        }

        _hasMoreHistory = page.Count > 0 && page.Count == 50;

        // Round 4 feature D: refresh the right sidebar from the
        // already-loaded lines (no extra history fetches).
        _sidebar.Populate(_messages);

        // Round 4 feature C: when the keyset pagination is exhausted
        // the button disappears instead of turning into a disabled
        // "Đã tải hết lịch sử" placeholder. The button is also hidden
        // while a load is in flight so a duplicate request cannot be
        // issued by double-clicking.
        HistoryButton.Visibility = _hasMoreHistory && !_historyPending
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        _ = LoadHistoryAsync(older: true);
    }

    // ------------------------------------------------------------------
    // Live pushes (feature B merge path)
    // ------------------------------------------------------------------

    /// <summary>Appends an incoming live message for the CURRENT
    /// conversation. Called by the host window for every
    /// private.received / groups.received push; the view filters by
    /// conversation id and dedups by message id.</summary>
    public void HandleLiveMessage(
        long? conversationId,
        long messageId,
        string sender,
        string text,
        string messageType)
    {
        if (conversationId is null || conversationId != _conversationId)
            return;

        if (!_knownMessageIds.Add(messageId))
            return;

        bool isAttachment = messageType == "ATTACHMENT";
        string rendered = isAttachment ? $"📎 {text}" : text;
        bool isOwn = string.Equals(sender, _myUsername, StringComparison.Ordinal);

        string header = isOwn
            ? DateTimeOffset.Now.ToString("HH:mm")
            : $"{sender} · {DateTimeOffset.Now:HH:mm}";

        _messages.Add(new ConversationLine(
            messageId, rendered, isOwn, isAttachment, header)
        {
            AttachmentCard = isAttachment
                ? CreateAttachmentCard(messageId, text)
                : null,
        });

        // Round 4 feature D: keep the right sidebar in sync with live
        // pushes (new images/files/links appear immediately).
        _sidebar.Populate(_messages);

        MessagesList.ScrollIntoView(_messages[^1]);
    }

    /// <summary>Appends the caller's own just-sent message (the send
    /// result carries the server-assigned message id).</summary>
    public void HandleOwnSentMessage(long messageId, string text)
    {
        if (!_knownMessageIds.Add(messageId))
            return;

        _messages.Add(new ConversationLine(
            messageId,
            text,
            IsOwn: true,
            HeaderText: DateTimeOffset.Now.ToString("HH:mm")));

        MessagesList.ScrollIntoView(_messages[^1]);
    }

    /// <summary>Adopts the conversation id resolved by the first
    /// send (feature B: composer stays enabled before this).</summary>
    public void AdoptConversationId(long conversationId)
    {
        _conversationId = conversationId;
        _hasMoreHistory = true;
        HistoryButton.Visibility = Visibility.Visible;
        _ = LoadHistoryAsync(older: false);
    }

    // ------------------------------------------------------------------
    // Sending
    // ------------------------------------------------------------------

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        await SendMessageAsync();
    }

    private async void MessageTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await SendMessageAsync();
        }
    }

    private async Task SendMessageAsync()
    {
        if (_sending)
            return;

        // Round 5 issue 3: a staged attachment is uploaded by the Send
        // action — selecting a file never sends anything by itself.
        if (_pendingAttachment is not null)
        {
            await SendPendingAttachmentAsync();
            return;
        }

        string text = MessageTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(text))
            return;

        if (text.Length > 4000)
        {
            StatusText.Text = "Tin nhắn tối đa 4000 ký tự.";
            return;
        }

        SendButton.IsEnabled = false;

        try
        {
            // Idempotency token: a retry with the same operationId
            // returns the original message instead of duplicating it.
            Guid operationId = Guid.NewGuid();

            if (_mode == ConversationMode.Private)
            {
                Contracts.PrivateSendResult result = await _connection.SendPrivateMessageAsync(
                    _conversationId, _otherUsername, operationId, text);

                if (result.Success)
                {
                    bool firstSend = !_conversationId.HasValue;
                    _conversationId = result.ConversationId;
                    MessageTextBox.Clear();
                    StatusText.Text = "";
                    HandleOwnSentMessage(result.MessageId, text);

                    if (firstSend)
                        AdoptConversationId(result.ConversationId);
                }
                else
                {
                    StatusText.Text = ErrorToVietnamese(result.ErrorCode, result.Message);
                }
            }
            else
            {
                Contracts.GroupSendResult result = await _connection.SendGroupMessageAsync(
                    _conversationId!.Value, operationId, text);

                if (result.Success)
                {
                    MessageTextBox.Clear();
                    StatusText.Text = "";
                    HandleOwnSentMessage(result.MessageId, text);
                }
                else
                {
                    StatusText.Text = ErrorToVietnamese(result.ErrorCode, result.Message);
                }
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không gửi được tin nhắn. Vui lòng thử lại.";
        }
        finally
        {
            SendButton.IsEnabled = _connection.IsConnected;
            MessageTextBox.Focus();
        }
    }

    /// <summary>Round 4 feature D: toggles the collapsible right
    /// sidebar (Ảnh / Tệp / Liên kết).</summary>
    private void SidebarToggleButton_Click(object sender, RoutedEventArgs e)
    {
        SidebarHost.Visibility =
            SidebarHost.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
    }

    // ------------------------------------------------------------------
    // Feature E: per-user delete (hide) conversation
    // ------------------------------------------------------------------

    private async void DeleteConversationButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
        {
            // Nothing sent yet — there is nothing stored to hide.
            ConversationHidden?.Invoke(this, EventArgs.Empty);
            return;
        }

        MessageBoxResult choice = MessageBox.Show(
            Window.GetWindow(this),
            "Bạn có chắc chắn muốn xóa cuộc trò chuyện này?",
            "Xóa cuộc trò chuyện",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (choice != MessageBoxResult.Yes)
            return;

        _sidebar.SetOptionsEnabled(false);

        try
        {
            Contracts.ConversationsHideResult result =
                await _connection.HideConversationAsync(_conversationId.Value);

            if (result.Success)
            {
                StatusText.Text = "";
                ConversationHidden?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                StatusText.Text = HideErrorToVietnamese(
                    result.ErrorCode, result.Message);
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không xóa được cuộc trò chuyện. Vui lòng thử lại.";
        }
        finally
        {
            _sidebar.SetOptionsEnabled(true);
        }
    }

    /// <summary>Maps conversations.hide error codes to Vietnamese.</summary>
    private static string HideErrorToVietnamese(
        string? errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "invalid_request" => "Yêu cầu không hợp lệ.",
        "not_found" => "Không tìm thấy cuộc trò chuyện này.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };

    // ------------------------------------------------------------------
    // Private-only: block the other participant
    // ------------------------------------------------------------------

    private async void BlockButton_Click(object sender, RoutedEventArgs e)
    {
        MessageBoxResult choice = MessageBox.Show(
            Window.GetWindow(this),
            $"Bạn có chắc muốn chặn {_otherUsername}? " +
            "Hai bên sẽ không thể nhắn tin cho nhau nữa.",
            "Xác nhận chặn người dùng",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (choice != MessageBoxResult.Yes)
            return;

        _sidebar.SetOptionsEnabled(false);

        try
        {
            Contracts.BlocksResult result = await _connection.BlockUserAsync(
                _otherUsername);

            if (result.Success)
            {
                StatusText.SetResourceReference(
                    System.Windows.Controls.TextBlock.ForegroundProperty,
                    "SuccessAccentBrush");
                StatusText.Text = $"Đã chặn {_otherUsername}. " +
                    "Hai bên không thể nhắn tin cho nhau nữa.";
            }
            else
            {
                StatusText.Text = BlockErrorToVietnamese(
                    result.ErrorCode, result.Message);
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không chặn được người dùng. Vui lòng thử lại.";
        }
        finally
        {
            _sidebar.SetOptionsEnabled(_connection.IsConnected);
        }
    }

    private static string BlockErrorToVietnamese(
        string? errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "invalid_username" => "Tên người dùng không hợp lệ.",
        "self_block" => "Bạn không thể chặn chính mình.",
        "not_found" => "Không tìm thấy người dùng này.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };

    // ------------------------------------------------------------------
    // Group management (group mode only)
    // ------------------------------------------------------------------

    /// <summary>Raised after the member list changes (a member was
    /// added from the View Members window) so the host can refresh
    /// its sidebar.</summary>
    public event EventHandler? MembersChanged;

    /// <summary>The group conversation currently rendered (null in
    /// private mode or before the first message).</summary>
    public long? CurrentGroupId =>
        _mode == ConversationMode.Group ? _conversationId : null;

    /// <summary>The group name currently rendered (empty in private
    /// mode).</summary>
    public string CurrentGroupName => _groupName;

    /// <summary>Round 4: opens the "Thành viên nhóm" window for the
    /// current group. The window lists ACTIVE members and offers the
    /// direct "Thêm thành viên" flow (no invitation/approval).</summary>
    private void ViewMembersButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue ||
            _mode != ConversationMode.Group)
        {
            return;
        }

        var window = new GroupMembersWindow(
            _connection, _conversationId.Value, _groupName, _myUsername)
        {
            Owner = Window.GetWindow(this)
        };

        window.MembersChanged += (_, _) =>
            MembersChanged?.Invoke(this, EventArgs.Empty);

        window.ShowDialog();
    }

    private async void LeaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        MessageBoxResult confirm = MessageBox.Show(
            Window.GetWindow(this),
            "Bạn có chắc muốn rời nhóm này không?",
            "Rời nhóm",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        await RunManagementActionAsync(
            () => _connection.LeaveGroupAsync(_conversationId.Value),
            closeOnSuccess: true);
    }

    private async void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        string? target = PromptForUsername("Loại thành viên", "Tên đăng nhập cần loại:");

        if (string.IsNullOrWhiteSpace(target))
            return;

        await RunManagementActionAsync(
            () => _connection.RemoveGroupMemberAsync(_conversationId.Value, target));
    }

    private async void PromoteButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        string? target = PromptForUsername("Thăng quyền ADMIN", "Tên đăng nhập cần thăng ADMIN:");

        if (string.IsNullOrWhiteSpace(target))
            return;

        await RunManagementActionAsync(
            () => _connection.SetGroupMemberRoleAsync(
                _conversationId.Value, target, "ADMIN"));
    }

    private async void DemoteButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        string? target = PromptForUsername("Hạ quyền", "Tên đăng nhập cần hạ thành MEMBER:");

        if (string.IsNullOrWhiteSpace(target))
            return;

        await RunManagementActionAsync(
            () => _connection.SetGroupMemberRoleAsync(
                _conversationId.Value, target, "MEMBER"));
    }

    private async void DeleteGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        // O6: deleting a group always requires an explicit
        // confirmation — the action is irreversible for members.
        MessageBoxResult confirm = MessageBox.Show(
            Window.GetWindow(this),
            "Bạn có chắc muốn XÓA nhóm này không? Lịch sử tin nhắn sẽ không thể xem tiếp và lời mời đang chờ sẽ bị hủy.",
            "Xóa nhóm",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
            return;

        await RunManagementActionAsync(
            () => _connection.DeleteGroupAsync(_conversationId.Value),
            closeOnSuccess: true);
    }

    /// <summary>Runs one management action with the buttons disabled
    /// and maps the outcome to Vietnamese feedback. closeOnSuccess
    /// raises ConversationHidden so the host returns to the empty
    /// state (leave/delete end this member's view of the group).</summary>
    private async Task RunManagementActionAsync(
        Func<Task<Contracts.GroupManagementResult>> action,
        bool closeOnSuccess = false)
    {
        SetManagementButtonsEnabled(false);

        try
        {
            Contracts.GroupManagementResult result = await action();

            if (result.Success)
            {
                StatusText.Text = result.Message;

                if (closeOnSuccess)
                    ConversationHidden?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                StatusText.Text = ErrorToVietnamese(result.ErrorCode, result.Message);
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không thực hiện được thao tác. Vui lòng thử lại.";
        }
        finally
        {
            SetManagementButtonsEnabled(_connection.IsConnected);
        }
    }

    private void SetManagementButtonsEnabled(bool enabled)
    {
        LeaveButton.IsEnabled = enabled;
        RemoveButton.IsEnabled = enabled;
        PromoteButton.IsEnabled = enabled;
        DemoteButton.IsEnabled = enabled;
        DeleteGroupButton.IsEnabled = enabled;
    }

    /// <summary>Minimal input dialog for a target username (M5-T6
    /// keeps the UI minimal — no member list is fetched; the server
    /// resolves and authorizes the target).</summary>
    private static string? PromptForUsername(string title, string prompt)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 320,
            Height = 150,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };

        var stack = new System.Windows.Controls.StackPanel { Margin = new Thickness(15) };

        var label = new System.Windows.Controls.TextBlock { Text = prompt };

        var input = new System.Windows.Controls.TextBox
        {
            Margin = new Thickness(0, 8, 0, 12)
        };

        System.Windows.Automation.AutomationProperties.SetAutomationId(
            input, "GroupTargetUsernameInput");

        var buttons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var ok = new System.Windows.Controls.Button
        {
            Content = "Xác nhận",
            Width = 80,
            IsDefault = true
        };

        var cancel = new System.Windows.Controls.Button
        {
            Content = "Hủy",
            Width = 80,
            Margin = new Thickness(8, 0, 0, 0),
            IsCancel = true
        };

        ok.Click += (_, _) => { dialog.DialogResult = true; };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        stack.Children.Add(label);
        stack.Children.Add(input);
        stack.Children.Add(buttons);
        dialog.Content = stack;

        input.Focus();

        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    // ------------------------------------------------------------------
    // M6-T2e: attachment upload / download
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // Round 5 issue 3: staged attachment composer
    // ------------------------------------------------------------------

    /// <summary>The staged (pending) attachment. Selecting a file only
    /// fills this state — NOTHING is uploaded, no token is requested
    /// and no message is persisted until the user clicks Gửi. Null
    /// when no attachment is staged.</summary>
    private PendingAttachment? _pendingAttachment;

    /// <summary>True while a send (text or attachment) is in flight —
    /// duplicate Send submissions are disabled.</summary>
    private bool _sending;

    /// <summary>Local reference to a file selected in the composer.
    /// The file is NOT opened or uploaded until Send; only metadata
    /// (name/size) is read at selection time.</summary>
    private sealed record PendingAttachment(
        string FullPath,
        string FileName,
        long SizeBytes)
    {
        public string SizeText => FormatSize(SizeBytes);

        public string DisplayText => $"{FileName} · {FormatSize(SizeBytes)}";

        internal static string FormatSize(long bytes)
        {
            if (bytes >= 1024 * 1024)
                return $"{(bytes / (1024.0 * 1024.0)):0.#} MB";
            if (bytes >= 1024)
                return $"{(bytes / 1024.0):0.#} KB";
            return $"{bytes} B";
        }
    }

    private void AttachButton_Click(object sender, RoutedEventArgs e)
    {
        StageAttachmentFromDialog();
    }

    /// <summary>Opens the file dialog and STAGES the selected file in
    /// the composer (pending chip). No upload, no token request, no
    /// message — the file is sent only when the user clicks Gửi.
    /// Typed text is preserved; selecting a different file replaces
    /// the pending one.</summary>
    private void StageAttachmentFromDialog()
    {
        if (!_conversationId.HasValue)
        {
            StatusText.Text = "Chưa có cuộc trò chuyện — hãy gửi một tin nhắn trước.";
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn tệp đính kèm",
            Filter = AttachmentDialogFilter
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        string fileName = Path.GetFileName(dialog.FileName);
        string? extension = Path.GetExtension(fileName)?.ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(fileName) ||
            !AllowedExtensions.Contains(extension))
        {
            StatusText.Text = "Loại tệp không được phép đính kèm.";
            return;
        }

        long size;
        try
        {
            size = new FileInfo(dialog.FileName).Length;
        }
        catch (IOException)
        {
            StatusText.Text = "Không đọc được thông tin tệp. Vui lòng thử lại.";
            return;
        }

        if (size < 1 || size > FileTransferLimits.MaxAttachmentBytes)
        {
            StatusText.Text = "Tệp phải có kích thước từ 1 byte đến 100 MB.";
            return;
        }

        // Stage only. The file reference is kept; the stream is opened
        // at Send time (so a file deleted/moved before Send is caught
        // then, and the whole file is never loaded into RAM).
        _pendingAttachment = new PendingAttachment(
            dialog.FileName, fileName, size);

        PendingAttachmentText.Text = _pendingAttachment.DisplayText;
        PendingAttachmentBar.Visibility = Visibility.Visible;
        StatusText.Text = "";
        SendButton.IsEnabled = _connection.IsConnected;
    }

    /// <summary>Removes the pending attachment (nothing was ever
    /// uploaded, so there is nothing to clean up server-side).</summary>
    private void RemovePendingAttachmentButton_Click(
        object sender, RoutedEventArgs e)
    {
        ClearPendingAttachment();
        StatusText.Text = "";
    }

    private void ClearPendingAttachment()
    {
        _pendingAttachment = null;
        PendingAttachmentText.Text = "";
        PendingAttachmentBar.Visibility = Visibility.Collapsed;
    }

    private async void MessagesList_MouseDoubleClick(
        object sender, MouseButtonEventArgs e)
    {
        // M6-T3 Phase D: only ATTACHMENT lines start a download —
        // double-clicking a TEXT line no longer fires a doomed token
        // request.
        if (MessagesList.SelectedItem is ConversationLine line &&
            line.IsAttachment)
        {
            await DownloadAttachmentAsync(line);
        }
    }

    /// <summary>Round 5 issue 3: uploads the PENDING attachment when
    /// the user clicks Gửi. The success condition is the server's
    /// COMMITTED attachment operation (the transfer status byte is
    /// written only after the DB commit) — never the token issuance
    /// and never the payload transfer alone. On failure the pending
    /// attachment is KEPT so the user can retry; on success it is
    /// cleared and the sender's history is reloaded so the committed
    /// attachment message actually appears (the server deliberately
    /// does not push the sender's own upload back).
    /// The operationId is preserved across retries of the same
    /// logical upload, so the server's idempotency path returns the
    /// original message instead of duplicating it.</summary>
    private async Task SendPendingAttachmentAsync()
    {
        if (_pendingAttachment is not { } pending || !_conversationId.HasValue)
            return;

        // Revalidate before sending: the file may have been deleted,
        // moved or modified since it was staged.
        FileInfo info;
        try
        {
            info = new FileInfo(pending.FullPath);
        }
        catch (IOException)
        {
            StatusText.Text = "Không đọc được tệp. Vui lòng chọn lại tệp đính kèm.";
            return;
        }

        if (!info.Exists)
        {
            StatusText.Text = "Tệp không còn tồn tại. Vui lòng chọn lại tệp đính kèm.";
            ClearPendingAttachment();
            return;
        }

        if (info.Length < 1 || info.Length > FileTransferLimits.MaxAttachmentBytes)
        {
            StatusText.Text = "Tệp phải có kích thước từ 1 byte đến 100 MB.";
            return;
        }

        // Disable duplicate Send submissions while the upload is in
        // flight; show the loading state.
        _sending = true;
        SendButton.IsEnabled = false;
        AttachButton.IsEnabled = false;
        RemovePendingAttachmentButton.IsEnabled = false;
        StatusText.Text = $"Đang gửi: {pending.FileName}";

        try
        {
            // Preserve the operationId across retries of the SAME
            // logical upload (a failed attempt keeps the pending
            // attachment and reuses the id; a NEW selection gets a
            // fresh id).
            _pendingOperationId ??= Guid.NewGuid();

            Contracts.FileTokenResult token = await _connection.RequestAttachmentUploadTokenAsync(
                _conversationId.Value, pending.FileName, info.Length,
                _pendingOperationId.Value);

            if (!token.Success || token.TransferToken is null)
            {
                StatusText.Text = FileTokenErrorToVietnamese(token.ErrorCode, token.Message);
                return;
            }

            // Streamed in 64 KB chunks by the transfer client — the
            // whole file is never loaded into RAM.
            await using var fileStream = new FileStream(
                pending.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);

            bool stored = await _connection.UploadAttachmentStreamAsync(
                token.TransferToken,
                token.Host,
                token.Port ?? FileTransferLimits.DefaultTransferPort,
                fileStream,
                info.Length);

            if (!stored)
            {
                // The server rejected the upload AFTER the transfer —
                // this is NOT a success. Keep the pending attachment
                // (and the operationId) so the user can retry.
                StatusText.Text = "Máy chủ từ chối tệp đính kèm.";
                return;
            }

            // Success = the server's committed attachment operation.
            // Clear the pending state and reload the history so the
            // committed attachment message appears in the sender's own
            // list (the server does not push the sender's own upload
            // back — the single status byte cannot carry the message
            // id).
            ClearPendingAttachment();
            _pendingOperationId = null;
            StatusText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                "SuccessAccentBrush");
            StatusText.Text = $"Đã gửi tệp đính kèm: {pending.FileName}.";
            await LoadHistoryAsync(older: false);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException ||
            ex is SocketException ||
            ex is EndOfStreamException)
        {
            // Retryable failure: keep the pending attachment and the
            // operationId; never show success.
            StatusText.Text = "Không tải lên được tệp. Vui lòng thử lại.";
        }
        finally
        {
            _sending = false;
            AttachButton.IsEnabled = _connection.IsConnected;
            RemovePendingAttachmentButton.IsEnabled = true;
            SendButton.IsEnabled = _connection.IsConnected;
            MessageTextBox.Focus();
        }
    }

    /// <summary>OperationId of the in-flight (or last failed) pending
    /// upload. Preserved across retries of the same logical upload so
    /// the server's idempotency path prevents duplicate messages; a
    /// NEW pending attachment resets it to null.</summary>
    private Guid? _pendingOperationId;

    private async Task DownloadAttachmentAsync(ConversationLine line)
    {
        AttachButton.IsEnabled = false;
        SendButton.IsEnabled = false;
        StatusText.Text = "Đang tải tệp đính kèm…";

        try
        {
            Contracts.FileTokenResult token = await _connection.RequestAttachmentDownloadTokenAsync(
                line.Id);

            if (!token.Success || token.TransferToken is null)
            {
                StatusText.Text = FileTokenErrorToVietnamese(token.ErrorCode, token.Message);
                return;
            }

            string suggestedName = ExtractFileName(line.Text) ?? "attachment";
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Lưu tệp đính kèm",
                FileName = suggestedName
            };

            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
                return;

            string targetPath = dialog.FileName;

            await using (var targetStream = new FileStream(
                targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var result = await _connection.DownloadAttachmentStreamAsync(
                    token.TransferToken,
                    token.Host,
                    token.Port ?? FileTransferLimits.DefaultTransferPort,
                    targetStream);

                if (result is null)
                {
                    StatusText.Text = "Máy chủ từ chối tải tệp.";
                    return;
                }

                if (result.Value.BytesWritten <= 0)
                {
                    StatusText.Text = "Máy chủ từ chối tải tệp.";
                    return;
                }
            }

            StatusText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                "SuccessAccentBrush");
            StatusText.Text = $"Đã tải tệp: {targetPath}.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException ||
            ex is SocketException ||
            ex is EndOfStreamException)
        {
            StatusText.Text = "Không tải được tệp. Vui lòng thử lại.";
        }
        finally
        {
            AttachButton.IsEnabled = _connection.IsConnected;
            SendButton.IsEnabled = _connection.IsConnected;
        }
    }

    /// <summary>Extracts a plausible file name from a chat line so the
    /// save dialog can suggest it (attachment messages display their
    /// original file name as text).</summary>
    private static string? ExtractFileName(string lineText)
    {
        // Lines look like "📎 name.ext" (attachment rows) — take the
        // last space-separated segment and validate it loosely.
        string candidate = lineText.Trim();

        if (candidate.StartsWith("📎"))
            candidate = candidate[1..].Trim();

        if (candidate.Length == 0 || candidate.Length > 255)
            return null;

        if (candidate.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        return candidate;
    }

    /// <summary>Maps file.token_result error codes to Vietnamese.</summary>
    private static string FileTokenErrorToVietnamese(
        string? errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "invalid_request" => "Yêu cầu tệp đính kèm không hợp lệ.",
        "invalid_file_name" => "Tên tệp không hợp lệ.",
        "unsupported_file_type" => "Loại tệp không được phép đính kèm.",
        "file_too_large" => "Tệp vượt quá giới hạn 100 MB.",
        "conversation_not_found" => "Không tìm thấy cuộc trò chuyện này.",
        "not_member" => "Bạn không phải thành viên của cuộc trò chuyện này.",
        "blocked" => "Không thể gửi tệp đến người dùng này.",
        "attachment_not_found" => "Tệp đính kèm không tồn tại hoặc đã bị xóa.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };

    private AttachmentPreviewCard CreateAttachmentCard(
        long messageId, string fileName)
    {
        return new AttachmentPreviewCard(
            messageId,
            fileName,
            DownloadAttachmentToTempFileAsync);
    }

    /// <summary>Downloads an attachment to a temp file for preview
    /// rendering (authorized token flow, no save dialog).</summary>
    private async Task<string?> DownloadAttachmentToTempFileAsync(
        long messageId, string suggestedName)
    {
        Contracts.FileTokenResult token = await _connection
            .RequestAttachmentDownloadTokenAsync(messageId);

        if (!token.Success || token.TransferToken is null)
            return null;

        string tempDir = Path.Combine(
            Path.GetTempPath(), "ChatAppPreview");
        Directory.CreateDirectory(tempDir);

        // The file name is display metadata; the temp path is built
        // from the message id + a random token, never from user input.
        string tempPath = Path.Combine(
            tempDir,
            $"{messageId}_{Guid.NewGuid():N}{Path.GetExtension(suggestedName)}");

        await using (var targetStream = new FileStream(
            tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var result = await _connection.DownloadAttachmentStreamAsync(
                token.TransferToken,
                token.Host,
                token.Port ?? FileTransferLimits.DefaultTransferPort,
                targetStream);

            if (result is null || result.Value.BytesWritten <= 0)
                return null;
        }

        return tempPath;
    }

    /// <summary>Round 5 issue 4: authorized SAVE flow used by the
    /// sidebar's file-row and image-overlay download buttons. Requests
    /// the download token, opens a SaveFileDialog (original filename
    /// suggested where safe) and streams the file through the TLS
    /// binary channel. Server storage paths are never exposed.</summary>
    private async Task DownloadAttachmentToDiskAsync(
        long messageId, string suggestedName)
    {
        StatusText.Text = "Đang tải tệp đính kèm…";

        try
        {
            Contracts.FileTokenResult token = await _connection
                .RequestAttachmentDownloadTokenAsync(messageId);

            if (!token.Success || token.TransferToken is null)
            {
                StatusText.Text = FileTokenErrorToVietnamese(
                    token.ErrorCode, token.Message);
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Lưu tệp đính kèm",
                FileName = suggestedName
            };

            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            {
                StatusText.Text = "";
                return;
            }

            string targetPath = dialog.FileName;

            await using (var targetStream = new FileStream(
                targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var result = await _connection.DownloadAttachmentStreamAsync(
                    token.TransferToken,
                    token.Host,
                    token.Port ?? FileTransferLimits.DefaultTransferPort,
                    targetStream);

                if (result is null || result.Value.BytesWritten <= 0)
                {
                    StatusText.Text = "Máy chủ từ chối tải tệp.";
                    return;
                }
            }

            StatusText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                "SuccessAccentBrush");
            StatusText.Text = $"Đã tải tệp: {targetPath}.";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException ||
            ex is SocketException ||
            ex is EndOfStreamException)
        {
            StatusText.Text = "Không tải được tệp. Vui lòng thử lại.";
        }
    }

    /// <summary>Maps server error codes to clear Vietnamese feedback
    /// (union of the private and group code sets).</summary>
    private static string ErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        "unauthorized" => "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        "self_message" => "Bạn không thể tự nhắn tin cho chính mình.",
        "not_found" => "Không tìm thấy người dùng hoặc cuộc trò chuyện này.",
        "blocked" => "Không thể gửi tin nhắn đến người dùng này.",
        "group_not_found" => "Không tìm thấy nhóm này.",
        "not_member" => "Chỉ thành viên đang hoạt động của nhóm mới có thể xem hoặc gửi tin nhắn.",
        "not_admin" => "Chỉ quản trị viên của nhóm mới có thể thực hiện thao tác này.",
        "not_active_member" => "Người dùng này không phải thành viên đang hoạt động của nhóm.",
        "target_not_found" => "Không tìm thấy người dùng này.",
        "invalid_role" => "Vai trò yêu cầu không hợp lệ.",
        "last_admin" => "Nhóm phải còn ít nhất một quản trị viên đang hoạt động.",
        "admin_limit_reached" => "Nhóm đã đạt số lượng quản trị viên tối đa (3).",
        "invalid_text" => "Tin nhắn phải chứa 1 đến 4000 ký tự.",
        "invalid_request" => "Yêu cầu không hợp lệ.",
        "operation_conflict" => "Yêu cầu bị từ chối: mã thao tác đã được dùng cho một tin nhắn khác.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
