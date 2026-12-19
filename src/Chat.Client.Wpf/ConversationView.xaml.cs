using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// M7-01: minimal ICommand implementation for the reaction chips
/// (the project has no shared RelayCommand). Always enabled — the
/// toggle handler applies its own in-flight guard.
/// </summary>
internal sealed class SimpleRelayCommand : ICommand
{
    private readonly Action<object?> _execute;

    public SimpleRelayCommand(Action<object?> execute) => _execute = execute;

    public event EventHandler? CanExecuteChanged
    {
        add { CommandManager.RequerySuggested += value; }
        remove { CommandManager.RequerySuggested -= value; }
    }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => _execute(parameter);
}

/// <summary>
/// M7-01 (Twemoji): XAML value converter mapping a reaction code to
/// its embedded color PNG pack URI. Uses the SAME mapping as the
/// pickers (<see cref="ConversationView.ReactionImageSource"/>).
/// An unknown code converts to DependencyProperty.UnsetValue so the
/// image renders empty rather than throwing.
/// </summary>
public sealed class ReactionEmojiSourceConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        string? source = value is string emoji
            ? ConversationView.ReactionImageSource(emoji)
            : null;

        return source is not null
            ? new System.Windows.Media.Imaging.BitmapImage(new Uri(source))
            : System.Windows.DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => System.Windows.Data.Binding.DoNothing;
}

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

        /// <summary>GROUP SYSTEM NOTIFICATIONS: true for durable
        /// SYSTEM rows (group event records). Rendered centered, gray,
        /// semi-bold, no bubble border, no avatar, no sender label,
        /// no reply/attachment actions.</summary>
        public bool IsSystem { get; init; }

        /// <summary>Date separators (presentation-only): the stored
        /// timestamp of a message row (UTC, exactly as the server
        /// returned it) — the display date is derived with the SAME
        /// ToLocalTime() conversion the message timestamps use.
        /// Separator rows carry the local calendar day they mark.</summary>
        public DateTimeOffset CreatedUtc { get; init; }

        /// <summary>Date separators: the local calendar day of the
        /// row (messages: CreatedUtc converted to the display time
        /// zone; separators: the day they label). Grouping key for
        /// the one-label-per-day rule.</summary>
        public DateTime LocalDate { get; init; }

        /// <summary>Date separators: true for the presentation-only
        /// centered date rows. They carry Id 0 (never a real message
        /// id), never enter the dedup set, never reach the sidebar,
        /// pagination cursor, unread counts or download actions.</summary>
        public bool IsDateSeparator { get; init; }

        /// <summary>M7-03: the rendered text for SYSTEM event rows —
        /// "HH:mm <event text>". The prefix is derived from
        /// <see cref="CreatedUtc"/> (the event's stored creation
        /// timestamp) with the SAME ToLocalTime() conversion the
        /// ordinary message timestamps use — never DateTime.Now or
        /// the render time. Computed, not stored: every render path
        /// (initial history, older pagination, live pushes,
        /// reopening) formats from the same source, so a refreshed
        /// or reloaded row can never accumulate a duplicate prefix
        /// (the stored <see cref="Text"/> is never mutated).</summary>
        public string SystemEventText =>
            $"{CreatedUtc.ToLocalTime().ToString("HH:mm")} {Text}";

        /// <summary>M7-01: the viewer's own reaction emoji (null when
        /// none) — drives the chip highlight and the toggle
        /// semantics (clicking the same emoji removes).</summary>
        public string? MyReaction { get; init; }

        /// <summary>M7-01: shared reaction counts (only count &gt; 0,
        /// canonical order). Null = no reactions — the strip is
        /// hidden. Never mutated in place; a reaction change replaces
        /// the whole line (with { }) so WPF re-renders.</summary>
        public IReadOnlyList<Contracts.ReactionCountItem>? ReactionCounts { get; init; }

        /// <summary>M7-02: true when the message was recalled ("delete
        /// for everyone") — the row renders the neutral "Tin nhắn đã
        /// được thu hồi" placeholder: no content, no attachment, no
        /// reaction strip, no reaction picker, no download. The id
        /// and chronological position are preserved.</summary>
        public bool IsRecalled { get; init; }

        /// <summary>M7-02 (selection indicators): true while the row
        /// is selected in multi-message selection mode. Bound by the
        /// circular indicator's IsChecked (blue inner dot when true).
        /// The authoritative state stays in
        /// <see cref="_selectedMessageIds"/> — this property is the
        /// per-row mirror updated by
        /// <see cref="RefreshSelectionVisuals"/> so the template can
        /// bind without a separate selection state.</summary>
        public bool IsSelected { get; init; }

        /// <summary>M7-02 (P1 fix): true while the row is ELIGIBLE for
        /// selection and selection mode is active — independent of
        /// whether the row is actually selected. Bound by the
        /// circular indicator's Visibility: the circle stays visible
        /// (empty) after the message is deselected, and collapses
        /// only when selection mode exits. Ineligible rows (date
        /// separators, SYSTEM notifications, recalled placeholders)
        /// are always false. Maintained by
        /// <see cref="RefreshSelectionVisuals"/> alongside
        /// <see cref="IsSelected"/>.</summary>
        public bool IsSelectionIndicatorVisible { get; init; }

        /// <summary>M7-01: computed chip list for the strip binding
        /// (rebuilt on every line replacement).</summary>
        public List<ReactionChip> ReactionChips =>
            BuildReactionChips(ReactionCounts, MyReaction);

        /// <summary>M7-01: computed strip visibility for the binding —
        /// collapsed when the message carries no reactions.</summary>
        public Visibility ReactionStripVisibility =>
            ReactionStripVisibilityOf(ReactionCounts);
    }

    /// <summary>M7-01: one clickable chip of the reaction strip.
    /// IsMine drives the highlight; the command binding routes the
    /// click to the view's toggle handler.</summary>
    public sealed record ReactionChip(
        string Emoji,
        int Count,
        bool IsMine);

    /// <summary>Username privacy (P0): presentation-only helper —
    /// returns the display name when present, otherwise a neutral
    /// placeholder. The login username is NEVER returned (same rule
    /// as ChatWindow.ResolveDisplayName).</summary>
    internal static string ResolveDisplayName(string? displayName)
        => string.IsNullOrWhiteSpace(displayName)
            ? "Người dùng"
            : displayName.Trim();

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

    /// <summary>Single-ADMIN ownership model: the caller's role in
    /// this group ("ADMIN" / "MEMBER" / "" for private chats).
    /// Drives the role-gated management row visibility.</summary>
    private string _myRole = "";

    /// <summary>Stale-role fix: true only when _myRole comes from an
    /// authoritative source (groups.members self-role, a confirmed
    /// Configure role, or a role_changed event). While false the
    /// admin actions stay disabled — a failed or missing role
    /// refresh must never enable them.</summary>
    private bool _roleConfirmed;

    private long? _oldestMessageId;
    private bool _hasMoreHistory = true;
    private bool _historyPending;

    /// <summary>Stale-result guard (feature B): incremented on every
    /// Configure; a history response captured an older token is
    /// discarded.</summary>
    private int _conversationToken;

    /// <summary>M7-01: in-flight reaction toggle guard — one request
    /// at a time per view; a second click while a request is pending
    /// is ignored (the ACK/push reconciles the final state).</summary>
    private bool _reactionPending;

    /// <summary>M7-01: the approved 6-emoji picker set (mirrors the
    /// server's allowlist and canonical order).</summary>
    internal static readonly string[] ReactionPickerEmojis =
        { "👍", "❤️", "😂", "😮", "😢", "😡" };

    /// <summary>M7-01 (Twemoji): legacy asset names for the six
    /// original quick reactions (their PNGs predate the catalog and
    /// keep their friendly file names).</summary>
    private static readonly Dictionary<string, string> LegacyEmojiAssetNames =
        new()
        {
            ["👍"] = "thumbsup",
            ["❤️"] = "heart",
            ["😂"] = "joy",
            ["😮"] = "openmouth",
            ["😢"] = "cry",
            ["😡"] = "rage",
        };

    /// <summary>M7-01 (full catalog): resolves the embedded color PNG
    /// pack URI for ANY catalog reaction. The six legacy reactions
    /// keep their original asset names; every other catalog entry
    /// resolves through the catalog's AssetName (Twemoji naming).
    /// Assets are unmodified Twemoji v17.0.3 72x72 PNGs, embedded as
    /// WPF Resource items in this assembly — no runtime fetching, no
    /// emoji font dependency. Used by BOTH the pickers and the
    /// reaction badge.</summary>
    internal static string? ReactionImageSource(string emoji)
    {
        if (LegacyEmojiAssetNames.TryGetValue(emoji, out string? legacy))
        {
            return "pack://application:,,,/Chat.Client.Wpf;component/Assets/Emoji/"
                + legacy + ".png";
        }

        return EmojiCatalog.ById.TryGetValue(emoji,
                out EmojiCatalog.EmojiEntry? entry)
            ? entry.PackUri
            : null;
    }

    /// <summary>Raised after the caller-only delete (feature E)
    /// succeeds, so the host can refresh its sidebar and show the
    /// empty state.</summary>
    public event EventHandler? ConversationHidden;

    /// <summary>M7-01: command bound by the reaction chips (XAML
    /// resolves it through the ListBox's DataContext — this view).
    /// Parameter is the clicked chip; the handler applies the
    /// explicit set/remove semantics.</summary>
    public System.Windows.Input.ICommand ToggleReactionCommand { get; }

    /// <summary>Round 4 feature D: the collapsible right sidebar
    /// (Ảnh / Tệp / Liên kết), hosted in SidebarHost.</summary>
    private readonly ConversationSidebar _sidebar;

    /// <summary>Date separators: slow tick that re-stamps the labels
    /// after a midnight rollover while the app stays open — the
    /// previous "Hôm nay" row becomes its formatted date even when
    /// no message arrives.</summary>
    private readonly DispatcherTimer _dateRefreshTimer;

    /// <summary>Date separators: the local calendar day the current
    /// labels were rendered for (change detection for the rollover
    /// refresh).</summary>
    private DateTime _lastRenderedLocalDate;

    public ConversationView(IChatTransport connection)
    {
        InitializeComponent();

        _connection = connection;
        MessagesList.ItemsSource = _messages;
        MessagesList.MouseDoubleClick += MessagesList_MouseDoubleClick;
        MessagesList.MouseRightButtonUp += MessagesList_MouseRightButtonUp;
        // M7-02: in selection mode a plain left click toggles the
        // clicked row's selection (by stable MessageId).
        MessagesList.PreviewMouseLeftButtonUp += MessagesList_PreviewMouseLeftButtonUp;

        // M7-01: the reaction chips' click command (XAML resolves it
        // through the ListBox's DataContext — this view).
        ToggleReactionCommand = new SimpleRelayCommand(
            param =>
            {
                if (param is ReactionChip chip)
                    _ = ToggleReactionAsync(chip);
            });

        // R7.1: the compact attachment grid was never rendered before —
        // the ItemsControl had no ItemsSource.
        PendingAttachmentsList.ItemsSource = _pendingAttachments;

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

        // R7.3-03: the sidebar's Unblock option relays to the unblock
        // flow (confirmation + server call).
        _sidebar.UnblockRequested += (_, _) => UnblockButton_Click(this, new RoutedEventArgs());

        // GROUP CHAT UI REDESIGN: the sidebar's "QUẢN LÝ NHÓM" actions
        // relay to the EXISTING management flows (same confirmations,
        // same server calls) — the sidebar itself never performs the
        // actions.
        _sidebar.ViewMembersRequested += (_, _) => ViewMembersButton_Click(this, new RoutedEventArgs());
        _sidebar.ChangeAdminRequested += (_, _) => TransferAdminButton_Click(this, new RoutedEventArgs());
        _sidebar.LeaveGroupRequested += (_, _) => LeaveButton_Click(this, new RoutedEventArgs());
        _sidebar.DeleteGroupRequested += (_, _) => DeleteGroupButton_Click(this, new RoutedEventArgs());

        // Gallery fix: clicking a sidebar thumbnail scrolls the message
        // list to the underlying attachment message (whose inline
        // preview card shows the full image).
        _sidebar.ImagePreviewRequested += Sidebar_ImagePreviewRequested;

        SidebarHost.Child = _sidebar;

        // Date separators: refresh the labels after a midnight
        // rollover. The slow tick covers an app left open across
        // midnight; the resume/focus hooks cover a machine suspended
        // at midnight (the timer alone would not fire while
        // suspended) — labels are re-stamped when the window
        // regains focus or resumes, even with no incoming message.
        _dateRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _dateRefreshTimer.Tick += (_, _) => RefreshDateSeparatorLabels();
        _dateRefreshTimer.Start();

        this.Loaded += (_, _) => HookWindowLifecycle();

        // M7-01 refinement: the popup is a top-layer element — it must
        // not outlive the view (window close / host swap).
        this.Unloaded += (_, _) => CloseReactionPopup();
    }

    /// <summary>Date separators: attaches the resume/focus refresh
    /// hooks to the hosting Window (found once, on first Load). The
    /// hooks live for the window's lifetime; the refresh itself is
    /// a no-op unless the local day actually changed.</summary>
    private void HookWindowLifecycle()
    {
        Window? window = Window.GetWindow(this);

        if (window is null)
            return;

        window.Activated += (_, _) => RefreshDateSeparatorLabels();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    /// <summary>Date separators: the machine resumed — the local day
    /// may have changed while suspended (midnight passed with the
    /// app inactive). Re-stamp the labels when the window is next
    /// visible.</summary>
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background,
            new Action(RefreshDateSeparatorLabels));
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
        string groupName = "",
        string myRole = "")
    {
        _mode = mode;
        _myUsername = myUsername;
        _otherUsername = otherUsername;
        _groupName = groupName;
        _conversationId = conversationId;

        // Stale-role fix: a role that was not supplied (or is empty)
        // is UNCONFIRMED — the admin actions stay disabled until the
        // authoritative groups.members refresh confirms the role.
        // A supplied role is trusted only until the same refresh
        // reconciles it.
        _myRole = (myRole ?? "").Trim().ToUpperInvariant();
        _roleConfirmed = !string.IsNullOrWhiteSpace(_myRole);

        // Stale-result guard: invalidate any in-flight history load
        // from the previous conversation.
        _conversationToken++;

        // M7-01 refinement: a picker left open belongs to the previous
        // conversation's message — never carry it over.
        CloseReactionPopup();

        // M7-02: selection mode belongs to the previous conversation —
        // exit it (restores the composer, clears the selection set).
        ExitSelectionMode();

        _messages.Clear();
        _knownMessageIds.Clear();
        _oldestMessageId = null;
        _hasMoreHistory = true;
        _historyPending = false;
        _lastRenderedLocalDate = default;

        // Round 4 feature D: clear stale sidebar data on every
        // conversation switch — the previous chat's images, files and
        // links must never leak into the new one.
        _sidebar.Clear();

        // Round 5 issue 3 / Round 6 issue 5: staged attachments belong
        // to the conversation they were staged in — never carry them
        // over.
        ClearPendingAttachment();
        _sending = false;

        TitleText.Text = title;

        bool isPrivate = mode == ConversationMode.Private;

        // Round 5 issue 5: Block and Delete moved into the sidebar's
        // "TÙY CHỌN CUỘC TRÒ CHUYỆN" section. PRIVATE only — the
        // section (and the Block action) is NEVER shown for groups.
        _sidebar.ShowConversationOptions(isPrivate);

        // R7.3-03: refresh the blocked state for this conversation so
        // the button shows "Chặn người dùng" or "Bỏ chặn" correctly.
        // Reset to not-blocked first; the async lookup corrects it.
        _sidebar.SetBlockedState(false);
        if (isPrivate && !string.IsNullOrWhiteSpace(otherUsername))
        {
            _ = RefreshBlockedStateAsync(otherUsername);
        }

        // GROUP CHAT UI REDESIGN: the management buttons moved into
        // the right sidebar's "QUẢN LÝ NHÓM" section (GROUP only,
        // role-gated). The header shows the ACTIVE member count
        // instead of management icons.
        // Stale-role fix: for groups the admin actions start DISABLED
        // unless the role was supplied AND confirmed; the async
        // authoritative refresh below reconciles them in place.
        bool isAdmin = _roleConfirmed && _myRole == "ADMIN";
        _sidebar.ShowGroupManagement(!isPrivate, isAdmin);
        _sidebar.SetGroupManagementEnabled(_connection.IsConnected);

        MemberCountText.Visibility = isPrivate
            ? Visibility.Collapsed : Visibility.Visible;
        MemberCountText.Text = "";

        // Populate the member count from the existing groups.members
        // data (no extra endpoint). Fire-and-forget: a failure simply
        // leaves the count empty until the next refresh.
        // Stale-role fix: the same response now also reconciles the
        // caller's role (authoritative server state) — an opening
        // with a stale or missing role self-corrects.
        if (!isPrivate && _conversationId.HasValue)
        {
            _ = RefreshMemberCountAsync();
        }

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
    // Date separators (presentation-only)
    // ------------------------------------------------------------------

    /// <summary>Builds one centered date-separator row. The label is
    /// "Hôm nay" for the CURRENT local day, otherwise dd/MM/yyyy —
    /// formatted at row-construction time from the row's local date
    /// (the same display time zone as the message timestamps:
    /// DateTimeOffset.ToLocalTime(), the local system zone).</summary>
    private static ConversationLine CreateDateSeparator(DateTime localDate)
    {
        string label = localDate == DateTime.Today
            ? "Hôm nay"
            : localDate.ToString("dd/MM/yyyy");

        return new ConversationLine(
            Id: 0, Text: label, IsOwn: false)
        {
            IsDateSeparator = true,
            LocalDate = localDate.Date
        };
    }

    /// <summary>Inserts a date separator directly above the item at
    /// <paramref name="messageIndex"/> when the previous rendered
    /// item belongs to a different local day (or there is no
    /// previous item — the first item of the list always gets a
    /// label). No-ops when a label for the same day is already
    /// directly above (pagination merge / live reuse).</summary>
    private void InsertSeparatorIfNeeded(int messageIndex, DateTime messageDate)
    {
        if (messageIndex > 0)
        {
            ConversationLine prev = _messages[messageIndex - 1];

            if (prev.IsDateSeparator)
            {
                if (prev.LocalDate == messageDate)
                    return; // label already present for this day
            }
            else if (prev.LocalDate == messageDate)
            {
                return; // same day as the previous message
            }
        }

        _messages.Insert(messageIndex, CreateDateSeparator(messageDate));
    }

    /// <summary>Date separators: rebuilds the label layout over the
    /// whole list — exactly ONE separator directly above the first
    /// item of each local day, none anywhere else. Idempotent: a
    /// page that overlaps the first visible day merges into it
    /// without a duplicate label, and out-of-order inserts cannot
    /// leave a stale label mid-list. Presentation-only: message rows
    /// (id > 0) are never touched, so pagination cursors, the dedup
    /// set, unread counts and attachment actions are unaffected.</summary>
    private void NormalizeDateSeparators()
    {
        DateTime? previousMessageDate = null;

        for (int i = 0; i < _messages.Count; )
        {
            ConversationLine row = _messages[i];

            if (row.IsDateSeparator)
            {
                bool needed = previousMessageDate.HasValue &&
                              row.LocalDate == previousMessageDate.Value;

                if (!needed)
                {
                    _messages.RemoveAt(i);
                    continue;
                }

                i++;
                continue;
            }

            bool labelNeeded = previousMessageDate is null ||
                               row.LocalDate != previousMessageDate.Value;

            if (labelNeeded)
            {
                bool hasLabel = i > 0 &&
                                _messages[i - 1].IsDateSeparator &&
                                _messages[i - 1].LocalDate == row.LocalDate;

                if (!hasLabel)
                {
                    _messages.Insert(i, CreateDateSeparator(row.LocalDate));
                    i++;
                }
            }

            previousMessageDate = row.LocalDate;
            i++;
        }
    }

    /// <summary>Midnight rollover: re-stamps every date-separator
    /// label against the CURRENT local day. The previous "Hôm nay"
    /// rows become their formatted date; the row that still starts
    /// the current day becomes "Hôm nay" again. No-op (cheap date
    /// comparison) unless the local day actually changed. Called by
    /// the slow timer, on window activation and on system resume —
    /// so the labels stay correct even when no message arrives.</summary>
    private void RefreshDateSeparatorLabels()
    {
        DateTime today = DateTime.Today;

        if (today == _lastRenderedLocalDate)
            return;

        _lastRenderedLocalDate = today;

        for (int i = 0; i < _messages.Count; i++)
        {
            ConversationLine row = _messages[i];

            if (!row.IsDateSeparator)
                continue;

            string label = row.LocalDate == today
                ? "Hôm nay"
                : row.LocalDate.ToString("dd/MM/yyyy");

            if (row.Text != label)
            {
                _messages[i] = row with { Text = label };
            }
        }
    }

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
                                      SenderDisplay: m.SenderDisplayName,
                                      Text: m.Text, Type: m.MessageType,
                                      Created: m.CreatedAtUtc,
                                      Recalled: m.Recalled))
                        .ToList(),
                    older,
                    result.HasMore);

                // Gallery fix: after the FIRST (newest) page, walk the
                // remaining pages in the background so the sidebar
                // gallery covers the complete authorized history.
                if (!older)
                    _ = SweepHistoryForGalleryAsync(token);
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
                                      SenderDisplay: m.SenderDisplayName,
                                      Text: m.Text, Type: m.MessageType,
                                      Created: m.CreatedAtUtc,
                                      Recalled: m.Recalled))
                        .ToList(),
                    older,
                    result.HasMore);

                // Gallery fix: same sweep for group conversations.
                if (!older)
                    _ = SweepHistoryForGalleryAsync(token);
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
    /// at the top. Gallery fix: takes the server's HasMore flag (from
    /// the repository's limit+1 probe) instead of guessing from the
    /// page size — an exactly-full final page is no longer misreported
    /// as having more history.</summary>
    private void MergeHistoryPage(
        List<(long Id, string Sender, string SenderDisplay, string Text,
            string Type, DateTimeOffset Created, bool Recalled)> page,
        bool older,
        bool serverHasMore)
    {
        var lines = page
            .Select(m =>
            {
                bool isAttachment = m.Type == "ATTACHMENT";
                // GROUP SYSTEM NOTIFICATIONS: durable SYSTEM rows are
                // server-formatted event records — rendered centered
                // and gray with no header, no bubble, no actions.
                bool isSystem = m.Type == "SYSTEM";
                // M7-02: a recalled row renders the neutral placeholder
                // — no content, no attachment, no reactions.
                bool isRecalled = m.Recalled;
                string rendered = isRecalled
                    ? "Tin nhắn đã được thu hồi"
                    : isAttachment ? $"📎 {m.Text}" : m.Text;
                bool isOwn = !isSystem && string.Equals(
                    m.Sender, _myUsername, StringComparison.Ordinal);

                // Username privacy (P0): the bubble header shows the
                // sender's DISPLAY NAME (neutral fallback) — never the
                // login username. The username is still used above for
                // isOwn routing only. SYSTEM rows carry no header.
                string header = isSystem
                    ? ""
                    : isOwn
                        ? m.Created.ToLocalTime().ToString("HH:mm")
                        : $"{ResolveDisplayName(m.SenderDisplay)} · {m.Created.ToLocalTime().ToString("HH:mm")}";

                return new ConversationLine(
                    m.Id, rendered, isOwn, isRecalled ? false : isAttachment, header)
                {
                    IsSystem = isSystem,
                    IsRecalled = isRecalled,
                    AttachmentCard = isAttachment && !isRecalled
                        ? CreateAttachmentCard(m.Id, m.Text)
                        : null,

                    // Date separators: the row's local calendar day
                    // (SAME display time zone as the HH:mm header —
                    // DateTimeOffset.ToLocalTime(), local system zone).
                    CreatedUtc = m.Created,
                    LocalDate = m.Created.ToLocalTime().Date,
                };
            })
            .ToList();

        if (!older)
        {
            foreach (ConversationLine line in lines)
            {
                if (!_knownMessageIds.Add(line.Id))
                    continue;

                // ORDER FIX (system event order): a non-clearing
                // reload (e.g. after an attachment upload) returns a
                // fresh newest page that can contain rows OLDER than
                // lines already rendered from live pushes (the actor
                // of a management event never receives a live push —
                // the durable SYSTEM row only shows up here). A blind
                // append would place those older rows BELOW newer
                // messages. Walk back past any lines with a LARGER id
                // and insert at the chronological position; equal ids
                // cannot occur (the dedup set already holds them).
                int insertIndex = _messages.Count;

                while (insertIndex > 0 &&
                       _messages[insertIndex - 1].Id > line.Id)
                {
                    insertIndex--;
                }

                // Date separators: a label goes directly above the
                // first item of each local day. When the row is
                // inserted BEFORE existing items (out-of-order live
                // rows), the day boundary shifts — re-stamp the
                // following items' labels afterwards (see below).
                bool dayChangesHere = insertIndex == 0 ||
                    _messages[insertIndex - 1].LocalDate != line.LocalDate;

                _messages.Insert(insertIndex, line);

                if (dayChangesHere)
                {
                    InsertSeparatorIfNeeded(insertIndex, line.LocalDate);
                }
            }

            // Date separators: rows inserted above an existing day
            // boundary can leave a stale label below (a label that no
            // longer starts its day). Rebuild pass: exactly one label
            // before the first item of each day, none elsewhere.
            NormalizeDateSeparators();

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

            // Date separators: the prepended page may overlap the
            // first previously-visible day. Rebuild pass merges that
            // day (no duplicate label) and labels every NEW day the
            // page introduced. The existing scroll position is kept:
            // the list grows at the top exactly as before this
            // feature (no ScrollIntoView / no scroll reset here).
            NormalizeDateSeparators();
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

        _hasMoreHistory = serverHasMore && page.Count > 0;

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
    // Gallery fix: complete-history sweep for the image gallery
    // ------------------------------------------------------------------

    /// <summary>True while the background gallery sweep is walking
    /// older history pages.</summary>
    private bool _gallerySweepPending;

    /// <summary>Hard cap on swept pages so a pathological history
    /// cannot loop forever (50 messages per page → 40 pages = 2000
    /// messages, far beyond any real conversation).</summary>
    private const int MaxGallerySweepPages = 40;

    /// <summary>After the newest page merges, walks the REMAINING
    /// history pages in the background (existing keyset API, no new
    /// protocol) so the sidebar gallery covers the COMPLETE authorized
    /// image history — lazy loading must not permanently hide images
    /// outside the first page. The message list itself is untouched:
    /// only the sidebar is fed, so no scrolling or rendering change.
    /// The sweep stops when the server reports HasMore=false, when the
    /// conversation switches, or when the cap is hit.</summary>
    private async Task SweepHistoryForGalleryAsync(int token)
    {
        if (_gallerySweepPending)
            return;

        _gallerySweepPending = true;

        try
        {
            for (int pageIndex = 0; pageIndex < MaxGallerySweepPages; pageIndex++)
            {
                if (token != _conversationToken ||
                    !_conversationId.HasValue ||
                    !_hasMoreHistory ||
                    !_oldestMessageId.HasValue)
                {
                    return;
                }

                long beforeId = _oldestMessageId.Value;

                List<(long Id, string Sender, string SenderDisplay, string Text,
                    string Type, DateTimeOffset Created, bool Recalled)> page;

                if (_mode == ConversationMode.Private)
                {
                    Contracts.PrivateHistoryResult result =
                        await _connection.GetPrivateHistoryAsync(
                            _conversationId.Value, beforeId, limit: 50);

                    if (token != _conversationToken)
                        return;

                    if (!result.Success)
                        return;

                    _hasMoreHistory = result.HasMore;

                    page = result.Messages
                        .Select(m => (Id: m.MessageId,
                                      Sender: m.SenderUsername,
                                      SenderDisplay: m.SenderDisplayName,
                                      Text: m.Text,
                                      Type: m.MessageType,
                                      Created: m.CreatedAtUtc,
                                      Recalled: m.Recalled))
                        .ToList();
                }
                else
                {
                    Contracts.GroupHistoryResult result =
                        await _connection.GetGroupHistoryAsync(
                            _conversationId.Value, beforeId, limit: 50);

                    if (token != _conversationToken)
                        return;

                    if (!result.Success)
                        return;

                    _hasMoreHistory = result.HasMore;

                    page = result.Messages
                        .Select(m => (Id: m.MessageId,
                                      Sender: m.SenderUsername,
                                      SenderDisplay: m.SenderDisplayName,
                                      Text: m.Text,
                                      Type: m.MessageType,
                                      Created: m.CreatedAtUtc,
                                      Recalled: m.Recalled))
                        .ToList();
                }

                if (page.Count == 0)
                {
                    _hasMoreHistory = false;
                    return;
                }

                // Gallery-only merge: dedup against known ids, update
                // the keyset cursor, and refresh ONLY the sidebar. The
                // message list and its scroll position are untouched.
                foreach ((long Id, string Sender, string SenderDisplay,
                    string Text, string Type, DateTimeOffset Created,
                    bool Recalled) row in page)
                {
                    _knownMessageIds.Add(row.Id);
                }

                long? pageOldestId = page.Min(m => m.Id);

                if (!_oldestMessageId.HasValue ||
                    pageOldestId.Value < _oldestMessageId.Value)
                {
                    _oldestMessageId = pageOldestId.Value;
                }

                _sidebar.Populate(BuildGalleryLines(page));

                if (!_hasMoreHistory)
                    return;
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            // The gallery keeps whatever pages were already merged;
            // the manual "Tải tin nhắn cũ hơn" button still works.
        }
        finally
        {
            _gallerySweepPending = false;
        }
    }

    /// <summary>Builds sidebar rows for one swept history page WITHOUT
    /// touching the rendered message list. Attachment rows become
    /// attachment lines (so the sidebar classifies images/files); text
    /// rows become plain lines (so the sidebar extracts links).</summary>
    private List<ConversationLine> BuildGalleryLines(
        List<(long Id, string Sender, string SenderDisplay, string Text,
            string Type, DateTimeOffset Created, bool Recalled)> page)
    {
        return page
            .Select(m =>
            {
                bool isAttachment = m.Type == "ATTACHMENT";
                // GROUP SYSTEM NOTIFICATIONS: SYSTEM rows are event
                // records — never gallery lines (no image/file/link
                // extraction from their formatted text).
                bool isSystem = m.Type == "SYSTEM";
                // M7-02: recalled rows NEVER reach the gallery — no
                // content, filename or link extraction from them.
                bool isRecalled = m.Recalled;
                string rendered = isRecalled
                    ? "Tin nhắn đã được thu hồi"
                    : isAttachment ? $"📎 {m.Text}" : m.Text;

                // Username privacy (P0): display name (neutral
                // fallback) — never the login username. SYSTEM rows
                // carry no header.
                string header = isSystem
                    ? ""
                    : $"{ResolveDisplayName(m.SenderDisplay)} · {m.Created.ToLocalTime():HH:mm}";

                return new ConversationLine(
                    m.Id, rendered, IsOwn: false,
                    isAttachment && !isRecalled, header)
                {
                    IsSystem = isSystem,
                    IsRecalled = isRecalled,
                };
            })
            .ToList();
    }

    /// <summary>Gallery fix: clicking a sidebar thumbnail scrolls the
    /// message list to the underlying attachment message. The inline
    /// preview card on that bubble shows the full image.</summary>
    private void Sidebar_ImagePreviewRequested(
        object? sender, long messageId)
    {
        ConversationLine? line = _messages.FirstOrDefault(
            m => m.Id == messageId);

        if (line is not null)
        {
            MessagesList.ScrollIntoView(line);
        }
    }

    // ------------------------------------------------------------------
    // Live pushes (feature B merge path)
    // ------------------------------------------------------------------

    /// <summary>Appends an incoming live message for the CURRENT
    /// conversation. Called by the host window for every
    /// private.received / groups.received push; the view filters by
    /// conversation id and dedups by message id.
    ///
    /// M7-03: the push's server-side persisted creation timestamp
    /// (<paramref name="createdAtUtc"/>) is the row's time source —
    /// the same value history will later return, so SYSTEM event
    /// prefixes and date separators match the history rendering
    /// exactly. The fallback (only when a payload lacks the field)
    /// is the receive time, never a fabricated event time.</summary>
    public void HandleLiveMessage(
        long? conversationId,
        long messageId,
        string sender,
        string text,
        string messageType,
        string senderDisplayName = "",
        DateTimeOffset? createdAtUtc = null)
    {
        if (conversationId is null || conversationId != _conversationId)
            return;

        if (!_knownMessageIds.Add(messageId))
            return;

        bool isAttachment = messageType == "ATTACHMENT";
        // GROUP SYSTEM NOTIFICATIONS: a live SYSTEM push carries the
        // real persisted message id — the same row history will later
        // return, so the id-based dedup above prevents duplicates.
        bool isSystem = messageType == "SYSTEM";
        string rendered = isAttachment ? $"📎 {text}" : text;
        bool isOwn = !isSystem && string.Equals(sender, _myUsername, StringComparison.Ordinal);

        // Username privacy (P0): the bubble header shows the sender's
        // DISPLAY NAME (neutral fallback) — never the login username.
        // The username is still used above for isOwn routing only.
        // SYSTEM rows carry no header.
        string header = isSystem
            ? ""
            : isOwn
                ? createdAtUtc?.ToLocalTime().ToString("HH:mm")
                    ?? DateTimeOffset.Now.ToString("HH:mm")
                : $"{ResolveDisplayName(senderDisplayName)} · {createdAtUtc?.ToLocalTime().ToString("HH:mm") ?? DateTimeOffset.Now.ToString("HH:mm")}";

        // Date separators: the live push's timestamp source is the
        // server's persisted creation time (M7-03) — the same value
        // and display zone the history rows use.
        DateTimeOffset liveCreated = createdAtUtc ?? DateTimeOffset.Now;

        _messages.Add(new ConversationLine(
            messageId, rendered, isOwn, isAttachment, header)
        {
            IsSystem = isSystem,
            AttachmentCard = isAttachment
                ? CreateAttachmentCard(messageId, text)
                : null,
            CreatedUtc = liveCreated,
            LocalDate = liveCreated.ToLocalTime().Date,
        });

        // Date separators: reuse the existing label when the last
        // rendered item is already this day; add one only when the
        // timeline gains an item from a different day (or the list
        // was empty).
        int last = _messages.Count - 1;
        InsertSeparatorIfNeeded(last, _messages[last].LocalDate);

        // Round 4 feature D: keep the right sidebar in sync with live
        // pushes (new images/files/links appear immediately).
        _sidebar.Populate(_messages);

        MessagesList.ScrollIntoView(_messages[^1]);
    }

    /// <summary>ORDER FIX (system event order): the legacy synthetic
    /// system-notification path was removed. Rendering BOTH the
    /// ephemeral groups.event push (synthetic negative id) and the
    /// durable groups.received push (real message id) produced two
    /// rows per management event and scrambled the chronology. The
    /// durable row — delivered live via <see cref="HandleLiveMessage"/>
    /// or fetched by history reload — is the ONLY render path. A
    /// server-side persistence failure degrades to "row appears on
    /// the next history reload", identical to any other persistence
    /// failure.</summary>
    /// <summary>Appends the caller's own just-sent message (the send
    /// result carries the server-assigned message id).</summary>
    public void HandleOwnSentMessage(long messageId, string text)
    {
        if (!_knownMessageIds.Add(messageId))
            return;

        // Date separators: the sender's own message is timestamped
        // with the local wall clock (same source as the HH:mm
        // header) — identical to the history rows' display zone.
        DateTimeOffset ownCreated = DateTimeOffset.Now;

        _messages.Add(new ConversationLine(
            messageId,
            text,
            IsOwn: true,
            HeaderText: ownCreated.ToLocalTime().ToString("HH:mm"))
        {
            CreatedUtc = ownCreated,
            LocalDate = ownCreated.ToLocalTime().Date,
        });

        // Date separators: label for a new day (no-op when the last
        // rendered item is already this day).
        int last = _messages.Count - 1;
        InsertSeparatorIfNeeded(last, _messages[last].LocalDate);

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
    // M7-01: message reactions
    // ------------------------------------------------------------------

    /// <summary>M7-01: builds the chip list for one line (binding
    /// helpers — the strip binds to these computed values).</summary>
    public static List<ReactionChip> BuildReactionChips(
        IReadOnlyList<Contracts.ReactionCountItem>? counts,
        string? myReaction)
    {
        if (counts is null || counts.Count == 0)
            return [];

        return counts
            .Select(c => new ReactionChip(
                c.Emoji, c.Count,
                IsMine: myReaction is not null &&
                        string.Equals(myReaction, c.Emoji, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>M7-01: strip visibility for one line — hidden when
    /// the message carries no reactions (empty summary is never
    /// rendered).</summary>
    public static Visibility ReactionStripVisibilityOf(
        IReadOnlyList<Contracts.ReactionCountItem>? counts)
        => counts is null || counts.Count == 0
            ? Visibility.Collapsed
            : Visibility.Visible;

    /// <summary>M7-01: applies a reaction summary to the line with the
    /// given message id IN PLACE (UI thread). Reconciles by stable
    /// message id; a stale update for a message no longer rendered is
    /// a no-op. Date separators and scroll position are untouched
    /// (the line object is replaced, not moved).</summary>
    public void ApplyReactionSummary(
        long messageId,
        IReadOnlyList<Contracts.ReactionCountItem>? counts,
        string? myReaction)
    {
        int index = FindLineIndexByMessageId(messageId);

        if (index < 0)
            return;

        ConversationLine updated = _messages[index] with
        {
            ReactionCounts = counts is { Count: > 0 } ? counts : null,
            MyReaction = myReaction,
        };

        _messages[index] = updated;

        // Round 4 feature D: keep the sidebar gallery in sync (it
        // reads the same collection).
        _sidebar.Populate(_messages);
    }

    /// <summary>M7-01: handles an incoming messages.reaction_updated
    /// push for the CURRENT conversation. The host window filters by
    /// conversation id and mode; this method only guards staleness
    /// and applies the summary. The push's MyEmoji is the
    /// RECIPIENT's own reaction (resolved per viewer server-side) —
    /// never the actor's selection, so no double-count from
    /// ACK + push is possible.</summary>
    public void HandleReactionUpdated(
        long? conversationId,
        long messageId,
        IReadOnlyList<Contracts.ReactionCountItem>? counts,
        string? myReaction)
    {
        if (conversationId is null || conversationId != _conversationId)
            return;

        ApplyReactionSummary(messageId, counts, myReaction);
    }

    /// <summary>M7-01: the chip click handler (command from XAML).
    /// EXPLICIT desired-state semantics: clicking the chip's emoji
    /// when it is the viewer's own sends a REMOVE; otherwise it sends
    /// a SET of that emoji. The server never toggles — a retried
    /// request is idempotent.</summary>
    private async Task ToggleReactionAsync(ReactionChip chip)
    {
        if (chip is null || !_conversationId.HasValue)
            return;

        int index = FindLineIndexByChip(chip);

        if (index < 0)
            return;

        ConversationLine line = _messages[index];

        if (line.IsDateSeparator || line.IsSystem || line.Id <= 0)
            return;

        bool removing = chip.IsMine;

        await SetReactionAsync(line.Id, removing ? null : chip.Emoji);
    }

    /// <summary>M7-01: locates the rendered line for a message id
    /// (skips date separators, which carry Id 0).</summary>
    private int FindLineIndexByMessageId(long messageId)
    {
        for (int i = 0; i < _messages.Count; i++)
        {
            if (_messages[i].Id == messageId && !_messages[i].IsDateSeparator)
                return i;
        }

        return -1;
    }

    /// <summary>M7-01: locates the line that owns a clicked chip by
    /// reference identity of the chip list (each line rebuilds its
    /// chips, so the chip's containing list identifies the line).</summary>
    private int FindLineIndexByChip(ReactionChip chip)
    {
        for (int i = 0; i < _messages.Count; i++)
        {
            IReadOnlyList<Contracts.ReactionCountItem>? counts =
                _messages[i].ReactionCounts;

            if (counts is null)
                continue;

            foreach (Contracts.ReactionCountItem c in counts)
            {
                if (string.Equals(c.Emoji, chip.Emoji, StringComparison.Ordinal) &&
                    c.Count == chip.Count)
                {
                    return i;
                }
            }
        }

        return -1;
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

        // Round 5 issue 3 / Round 6 issue 5: staged attachments are
        // uploaded by the Send action — selecting files never sends
        // anything by itself.
        if (_pendingAttachments.Count > 0)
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

        // R7.3-04: approved confirmation wording. WPF MessageBox
        // cannot custom-label its buttons, so the standard Yes/No
        // pair is used ("Yes" executes the hide, "No" cancels).
        MessageBoxResult choice = MessageBox.Show(
            Window.GetWindow(this),
            "Cuộc trò chuyện sẽ được ẩn khỏi danh sách của bạn. " +
            "Lịch sử trò chuyện của người còn lại không bị ảnh hưởng.",
            "Xóa cuộc trò chuyện?",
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
            "Bạn có chắc muốn chặn người dùng này? " +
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
                StatusText.Text = "Đã chặn người dùng. " +
                    "Hai bên không thể nhắn tin cho nhau nữa.";
                _sidebar.SetBlockedState(true);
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

    /// <summary>R7.3-03: unblock flow — confirmation dialog with the
    /// approved wording, then blocks.remove. On success the button
    /// returns to "Chặn người dùng"; on failure the blocked state is
    /// kept and the error is shown.</summary>
    private async void UnblockButton_Click(object sender, RoutedEventArgs e)
    {
        MessageBoxResult choice = MessageBox.Show(
            Window.GetWindow(this),
            "Bạn có chắc chắn muốn bỏ chặn người dùng này?",
            "Bỏ chặn người dùng?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (choice != MessageBoxResult.Yes)
            return;

        _sidebar.SetOptionsEnabled(false);

        try
        {
            Contracts.BlocksResult result = await _connection.UnblockUserAsync(
                _otherUsername);

            if (result.Success)
            {
                StatusText.SetResourceReference(
                    System.Windows.Controls.TextBlock.ForegroundProperty,
                    "SuccessAccentBrush");
                StatusText.Text = "Đã bỏ chặn người dùng. Hai bên có thể nhắn tin cho nhau trở lại.";
                _sidebar.SetBlockedState(false);
            }
            else
            {
                // Keep the blocked state — the server still blocks.
                _sidebar.SetBlockedState(true);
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
            _sidebar.SetBlockedState(true);
            StatusText.Text = "Không bỏ chặn được người dùng. Vui lòng thử lại.";
        }
        finally
        {
            _sidebar.SetOptionsEnabled(_connection.IsConnected);
        }
    }

    /// <summary>R7.3-03: resolves the current blocked state for the
    /// given user from blocks.list and updates the sidebar button.
    /// Non-fatal: a failed lookup simply leaves the default
    /// "Chặn người dùng" label.</summary>
    private async Task RefreshBlockedStateAsync(string otherUsername)
    {
        try
        {
            Contracts.BlocksResult result = await _connection.ListBlockedUsersAsync();

            if (!result.Success)
                return;

            bool isBlocked = result.Blocked.Any(b => string.Equals(
                b.Username, otherUsername, StringComparison.Ordinal));

            _sidebar.SetBlockedState(isBlocked);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            // Non-fatal: the button keeps its default label.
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
            _connection, _conversationId.Value, _groupName, _myUsername,
            viewerRole: _myRole)
        {
            Owner = Window.GetWindow(this)
        };

        window.MembersChanged += (_, _) =>
        {
            // GROUP CHAT UI REDESIGN: keep the header member count in
            // sync with add/remove actions from the members window.
            MembersChanged?.Invoke(this, EventArgs.Empty);
            _ = RefreshMemberCountAsync();
        };

        window.ShowDialog();
    }

    private async void LeaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        // Single-ADMIN ownership model: the sole ADMIN cannot leave
        // directly (the server enforces MinActiveAdmins = 1 and would
        // reject a bare leave with last_admin). Offer
        // transfer-and-leave, or dissolving the group entirely.
        if (_myRole == "ADMIN")
        {
            MessageBoxResult choice = MessageBox.Show(
                Window.GetWindow(this),
                "Bạn là quản trị viên duy nhất của nhóm.",
                "Rời nhóm — quản trị viên duy nhất",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (choice == MessageBoxResult.Cancel)
                return;

            if (choice == MessageBoxResult.No)
            {
                // Sole-admin dissolve: reuse the existing delete flow
                // (soft-delete + cancel pending invitations).
                DeleteGroupButton_Click(sender, e);
                return;
            }

            // Yes: open the successor-selection window (no free-text
            // username input). On success the atomic
            // transfer-and-leave transaction has completed.
            string? successor = SuccessorSelectionWindow.SelectSuccessor(
                Window.GetWindow(this), _connection, _conversationId.Value,
                _groupName, _myUsername,
                title: "Chuyển quyền và rời nhóm");

            if (string.IsNullOrWhiteSpace(successor))
                return;

            await RunManagementActionAsync(
                () => _connection.TransferGroupAdminAsync(
                    _conversationId.Value, successor,
                    leaveAfterTransfer: true),
                closeOnSuccess: true,
                demoteCallerOnSuccess: true);
            return;
        }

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

    /// <summary>Single-ADMIN ownership model: the current ADMIN
    /// transfers ownership to an ACTIVE MEMBER. The server performs
    /// an atomic swap (demote caller + promote successor in ONE
    /// transaction); there is never a moment with two ADMINs or
    /// zero ADMINs visible to other members. The successor is picked
    /// from a member-selection list — no free-text username.</summary>
    private async void TransferAdminButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_conversationId.HasValue)
            return;

        string? target = SuccessorSelectionWindow.SelectSuccessor(
            Window.GetWindow(this), _connection, _conversationId.Value,
            _groupName, _myUsername,
            title: "Chuyển quyền trưởng nhóm");

        if (string.IsNullOrWhiteSpace(target))
            return;

        MessageBoxResult confirm = MessageBox.Show(
            Window.GetWindow(this),
            $"Chuyển quyền trưởng nhóm cho '{target}'?\n\n" +
            "Bạn sẽ trở thành thành viên thường.\n" +
            "Người được chọn sẽ trở thành trưởng nhóm.",
            "Chuyển quyền trưởng nhóm?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        // Stale-role fix: demoteCallerOnSuccess — the transfer ACK is
        // authoritative for the caller (atomic swap: old admin →
        // MEMBER), so the admin actions disable immediately on ACK,
        // then the authoritative groups.members refresh reconciles.
        await RunManagementActionAsync(
            () => _connection.TransferGroupAdminAsync(
                _conversationId.Value, target),
            demoteCallerOnSuccess: true);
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
    /// state (leave/delete end this member's view of the group).
    ///
    /// Stale-role fix: on a SUCCESSFUL transfer ACK the caller is
    /// immediately demoted locally (the server's atomic swap means
    /// the ACK itself is authoritative — the old admin is now a
    /// MEMBER), so the admin actions disable right away without
    /// waiting for any unrelated refresh. The authoritative
    /// groups.members reconciliation then confirms the state. On
    /// failure or cancellation NOTHING changes — the previous role
    /// and enabled state are preserved.</summary>
    private async Task RunManagementActionAsync(
        Func<Task<Contracts.GroupManagementResult>> action,
        bool closeOnSuccess = false,
        bool demoteCallerOnSuccess = false)
    {
        SetManagementButtonsEnabled(false);

        long actionConversationId = _conversationId ?? 0;

        try
        {
            Contracts.GroupManagementResult result = await action();

            // Stale guard: the user switched conversations while the
            // call was in flight — never apply the outcome to a
            // different group.
            if (actionConversationId != (_conversationId ?? 0))
                return;

            if (result.Success)
            {
                StatusText.Text = result.Message;

                if (demoteCallerOnSuccess)
                {
                    // The transfer ACK is authoritative for the
                    // CALLER: the atomic swap made them a MEMBER.
                    // Disable the admin actions immediately, then
                    // reconcile with the server state.
                    _myRole = "MEMBER";
                    _roleConfirmed = true;
                    _sidebar.ShowGroupManagement(true, isAdmin: false);
                    _sidebar.SetGroupManagementEnabled(_connection.IsConnected);
                }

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
            // Stale guard again: only re-enable when still on the
            // same conversation.
            if (actionConversationId == (_conversationId ?? 0))
            {
                SetManagementButtonsEnabled(_connection.IsConnected);
            }
        }
    }

    /// <summary>GROUP CHAT UI REDESIGN: refreshes the header member
    /// count from the existing groups.members data (the same call the
    /// View Members window uses — no new endpoint). A failure simply
    /// leaves the previous count in place.
    ///
    /// Stale-role fix: the SAME response is the authoritative role
    /// source — the caller's own row (matched by username, never by
    /// display name or notification text) carries the server-side
    /// role. The open sidebar is updated IN PLACE (no workspace
    /// recreation, no history/draft/scroll reset). Guarded by the
    /// conversation id and the conversation token: an older response
    /// can never restore a stale ADMIN state or touch a different
    /// group. On refresh FAILURE the confirmed role is kept but the
    /// admin actions are NOT enabled from an unconfirmed state.</summary>
    private async Task RefreshMemberCountAsync()
    {
        if (!_conversationId.HasValue ||
            _mode != ConversationMode.Group)
        {
            return;
        }

        long conversationId = _conversationId.Value;
        int token = _conversationToken;

        try
        {
            Contracts.GroupsMembersResult result =
                await _connection.ListGroupMembersAsync(conversationId);

            // Stale guard: the user switched conversations meanwhile.
            if (token != _conversationToken ||
                conversationId != _conversationId ||
                _mode != ConversationMode.Group)
            {
                return;
            }

            if (result.Success)
            {
                UpdateMemberCount(result.Members.Count);

                // Authoritative role reconciliation: find MY row by
                // the authenticated username (never by display name).
                Contracts.GroupMemberItem? self = result.Members.FirstOrDefault(
                    m => string.Equals(
                        m.Username, _myUsername,
                        StringComparison.OrdinalIgnoreCase));

                if (self is not null)
                {
                    string serverRole = self.Role.Trim().ToUpperInvariant();

                    if (_myRole != serverRole || !_roleConfirmed)
                    {
                        _myRole = serverRole;
                        _roleConfirmed = true;
                        _sidebar.ShowGroupManagement(
                            isGroup: true, isAdmin: serverRole == "ADMIN");
                        _sidebar.SetGroupManagementEnabled(_connection.IsConnected);
                    }
                }
                // self is null: the caller is not an ACTIVE member
                // (e.g. removed/left elsewhere) — keep the current
                // gating; the server remains authoritative for any
                // action attempt.
            }
            else
            {
                // Refresh failed: an UNCONFIRMED role must not gain
                // admin actions. A previously confirmed role stays
                // (the last known authoritative state) — the server
                // still rejects unauthorized actions.
                if (!_roleConfirmed)
                {
                    _sidebar.ShowGroupManagement(isGroup: true, isAdmin: false);
                    _sidebar.SetGroupManagementEnabled(_connection.IsConnected);
                }
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            // Non-fatal: the count stays as-is until the next refresh.
            // Same unconfirmed-role rule as the failure branch above.
            if (token == _conversationToken &&
                conversationId == _conversationId &&
                !_roleConfirmed)
            {
                _sidebar.ShowGroupManagement(isGroup: true, isAdmin: false);
                _sidebar.SetGroupManagementEnabled(_connection.IsConnected);
            }
        }
    }

    /// <summary>GROUP CHAT UI REDESIGN: renders the ACTIVE member
    /// count below the group title ("N thành viên", no prefix).</summary>
    public void UpdateMemberCount(int activeMemberCount)
    {
        if (_mode != ConversationMode.Group)
            return;

        MemberCountText.Text = activeMemberCount <= 0
            ? ""
            : $"{activeMemberCount} thành viên";
    }

    /// <summary>GROUP CHAT UI REDESIGN: called by the host after a
    /// groups.event (member added/removed/left, role changed) so the
    /// header count and the role-gated sidebar actions stay in sync
    /// without a full conversation re-Configure.
    ///
    /// Stale-role fix: a role_changed event does NOT blindly adopt
    /// the event's NewRole — that value describes the EVENT TARGET
    /// (e.g. the new admin), not necessarily the receiving client.
    /// The event only TRIGGERS an authoritative groups.members
    /// refresh, which resolves the caller's own role from the
    /// server. (Exception: the transfer event's target IS the
    /// successor, but a third member must not adopt ADMIN from it —
    /// hence the refresh instead of the inference.)</summary>
    public void HandleGroupMembershipChanged(string? eventType, string? newRole)
    {
        if (_mode != ConversationMode.Group)
            return;

        // Any membership/role event may have changed MY role —
        // reconcile from the authoritative source instead of
        // inferring from the event payload.
        _ = RefreshMemberCountAsync();
    }

    private void SetManagementButtonsEnabled(bool enabled)
    {
        // GROUP CHAT UI REDESIGN: the management buttons live in the
        // sidebar now — the old ManagementRow is gone.
        _sidebar.SetGroupManagementEnabled(enabled);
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
    // Round 5 issue 3 / Round 6 issue 5: staged attachment composer
    // ------------------------------------------------------------------

    /// <summary>The staged (pending) attachments. Selecting files only
    /// fills this collection — NOTHING is uploaded, no token is
    /// requested and no message is persisted until the user clicks
    /// Gửi. Round 6 issue 5: MULTIPLE files are supported; each file
    /// keeps its own operationId for idempotent retries.</summary>
    private readonly System.Collections.ObjectModel.ObservableCollection<PendingAttachment>
        _pendingAttachments = new();

    /// <summary>True while a send (text or attachment) is in flight —
    /// duplicate Send submissions are disabled.</summary>
    private bool _sending;

    /// <summary>Local reference to a file selected in the composer.
    /// The file is NOT opened or uploaded until Send; only metadata
    /// (name/size) is read at selection time. Round 6: carries its
    /// own operationId (assigned at first send attempt) so each file
    /// retries idempotently and independently.
    /// <para>R7-02: now an observable ViewModel — each card tracks its
    /// OWN byte-level progress (real bytes written to the network
    /// stream), upload status and error message. Property-change
    /// notifications are marshalled to the UI thread by the progress
    /// callback (IProgress<T> posts to the captured sync context).</para></summary>
    private sealed class PendingAttachment : System.ComponentModel.INotifyPropertyChanged
    {
        private long _uploadedBytes;
        private string _statusText = "Đang chờ";
        private string? _errorMessage;

        public PendingAttachment(string fullPath, string fileName, long sizeBytes)
        {
            FullPath = fullPath;
            FileName = fileName;
            SizeBytes = sizeBytes;
        }

        public string FullPath { get; }
        public string FileName { get; }
        public long SizeBytes { get; }

        public Guid? OperationId { get; set; }

        /// <summary>Bytes actually written to the network stream so far
        /// (real transfer activity — never simulated).</summary>
        public long UploadedBytes
        {
            get => _uploadedBytes;
            private set
            {
                // Clamp: progress must never exceed 100%.
                _uploadedBytes = Math.Min(value, SizeBytes);
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(ProgressPercentText));
            }
        }

        /// <summary>0–100, derived from real transferred bytes.</summary>
        public double ProgressPercent => SizeBytes > 0
            ? 100.0 * _uploadedBytes / SizeBytes
            : 0.0;

        public string ProgressPercentText => $"{ProgressPercent:0}%";

        /// <summary>Human-readable upload status (Vietnamese).</summary>
        public string StatusText
        {
            get => _statusText;
            set { _statusText = value; OnPropertyChanged(); }
        }

        /// <summary>Set when the upload fails; shown on the card and
        /// the file stays retryable.</summary>
        public string? ErrorMessage
        {
            get => _errorMessage;
            set
            {
                _errorMessage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ErrorVisibility));
            }
        }

        public Visibility ErrorVisibility => string.IsNullOrEmpty(_errorMessage)
            ? Visibility.Collapsed : Visibility.Visible;

        // ---- R7.1 state machine (mutually exclusive visuals) ----
        // Pending / Uploading / Confirming: filename + progress line +
        // percentage. Completed: filename + green checkmark ONLY.
        // Failed: filename + failure indication, NEVER a checkmark.

        /// <summary>True until the server confirms storage — the
        /// progress line + percentage stay visible (at 100% while
        /// awaiting confirmation, per the state rules).</summary>
        public bool IsCompleted { get; private set; }

        /// <summary>True only on failure — suppresses the progress
        /// line and guarantees no green checkmark.</summary>
        public bool IsFailed { get; private set; }

        /// <summary>Progress line + percentage: visible while pending,
        /// uploading or awaiting confirmation; hidden when completed
        /// or failed.</summary>
        public Visibility ProgressVisibility =>
            IsCompleted || IsFailed ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>Green checkmark: ONLY after the server confirmed
        /// storage. Never shown while uploading, confirming or
        /// failed.</summary>
        public Visibility CheckVisibility =>
            IsCompleted ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>Failure indication: only on the failed path.</summary>
        public Visibility FailedVisibility =>
            IsFailed ? Visibility.Visible : Visibility.Collapsed;

        public string SizeText => FormatSize(SizeBytes);

        public string DisplayText => $"{FileName} · {FormatSize(SizeBytes)}";

        /// <summary>Resets the card for a retry (operationId is
        /// deliberately PRESERVED — idempotency across retries).</summary>
        public void ResetForRetry()
        {
            UploadedBytes = 0;
            ErrorMessage = null;
            IsCompleted = false;
            IsFailed = false;
            StatusText = "Đang chờ";
            OnStateChanged();
        }

        /// <summary>Called from the upload path with REAL cumulative
        /// byte counts. IProgress<T> marshals to the UI thread.</summary>
        public void ReportUploaded(long bytes)
        {
            UploadedBytes = bytes;
            StatusText = "Đang tải lên";
        }

        /// <summary>All bytes sent; the server has not confirmed
        /// persistence yet — NEVER show success at this point.</summary>
        public void MarkConfirming()
        {
            UploadedBytes = SizeBytes;
            StatusText = "Đang xác nhận";
        }

        public void MarkCompleted()
        {
            UploadedBytes = SizeBytes;
            IsCompleted = true;
            IsFailed = false;
            StatusText = "Hoàn tất";
            OnStateChanged();
        }

        public void MarkFailed(string message)
        {
            ErrorMessage = message;
            IsCompleted = false;
            IsFailed = true;
            StatusText = "Thất bại";
            OnStateChanged();
        }

        /// <summary>Notifies the visibility-state bindings after any
        /// state-machine transition.</summary>
        private void OnStateChanged()
        {
            OnPropertyChanged(nameof(ProgressVisibility));
            OnPropertyChanged(nameof(CheckVisibility));
            OnPropertyChanged(nameof(FailedVisibility));
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(
            [System.Runtime.CompilerServices.CallerMemberName]
            string? propertyName = null)
            => PropertyChanged?.Invoke(
                this, new System.ComponentModel.PropertyChangedEventArgs(propertyName!));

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

    /// <summary>Opens the file dialog and STAGES the selected files
    /// in the composer (pending chips). No upload, no token request,
    /// no message — files are sent only when the user clicks Gửi.
    /// Round 6 issue 5: MULTIPLE files can be selected at once; each
    /// is validated independently (extension + size) and invalid ones
    /// are reported and skipped, valid ones staged.</summary>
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
            Filter = AttachmentDialogFilter,
            Multiselect = true
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        int staged = 0;
        var rejected = new List<string>();

        foreach (string fullPath in dialog.FileNames)
        {
            string fileName = Path.GetFileName(fullPath);
            string? extension = Path.GetExtension(fileName)?.ToLowerInvariant();

            if (string.IsNullOrWhiteSpace(fileName) ||
                !AllowedExtensions.Contains(extension))
            {
                rejected.Add($"{fileName} (loại tệp không được phép)");
                continue;
            }

            long size;
            try
            {
                size = new FileInfo(fullPath).Length;
            }
            catch (IOException)
            {
                rejected.Add($"{fileName} (không đọc được)");
                continue;
            }

            if (size < 1 || size > FileTransferLimits.MaxAttachmentBytes)
            {
                rejected.Add($"{fileName} (kích thước không hợp lệ)");
                continue;
            }

            // Stage only. The file reference is kept; the stream is
            // opened at Send time (so a file deleted/moved before Send
            // is caught then, and the whole file is never loaded into
            // RAM).
            _pendingAttachments.Add(new PendingAttachment(
                fullPath, fileName, size));
            staged++;
        }

        UpdatePendingAttachmentBar();

        if (rejected.Count > 0)
        {
            StatusText.Text =
                $"Bỏ qua {rejected.Count} tệp không hợp lệ: " +
                string.Join(", ", rejected.Take(3)) +
                (rejected.Count > 3 ? "…" : "");
        }
        else
        {
            StatusText.Text = "";
        }

        if (staged > 0)
            SendButton.IsEnabled = _connection.IsConnected;
    }

    /// <summary>Syncs the chip bar visibility with the collection.</summary>
    private void UpdatePendingAttachmentBar()
    {
        PendingAttachmentBar.Visibility = _pendingAttachments.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Removes ONE pending attachment (nothing was ever
    /// uploaded, so there is nothing to clean up server-side).</summary>
    private void RemovePendingAttachmentButton_Click(
        object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button button &&
            button.Tag is PendingAttachment pending)
        {
            _pendingAttachments.Remove(pending);
            UpdatePendingAttachmentBar();
        }

        StatusText.Text = "";
    }

    private void ClearPendingAttachment()
    {
        _pendingAttachments.Clear();
        UpdatePendingAttachmentBar();
    }

    private async void MessagesList_MouseDoubleClick(
        object sender, MouseButtonEventArgs e)
    {
        // M6-T3 Phase D: only ATTACHMENT lines start a download —
        // double-clicking a TEXT line no longer fires a doomed token
        // request.
        // M7-02: recalled rows never download (no attachment card, no
        // token request — the server rejects them anyway).
        if (MessagesList.SelectedItem is ConversationLine line &&
            line.IsAttachment && !line.IsRecalled)
        {
            await DownloadAttachmentAsync(line);
        }
    }

    /// <summary>M7-02: in selection mode a plain left click toggles
    /// the clicked row's selection (by stable MessageId). Recalled
    /// rows, date separators and SYSTEM rows are never selectable.
    /// Attachment interactions are suppressed while selecting — no
    /// accidental downloads. Outside selection mode this is a no-op
    /// (normal click/selection behavior is untouched).</summary>
    private void MessagesList_PreviewMouseLeftButtonUp(
        object sender, MouseButtonEventArgs e)
    {
        if (!_selectionMode)
            return;

        // Resolve the row under the mouse from the hit-test source —
        // SelectionChanged may not have fired yet at preview time.
        if (e.OriginalSource is System.Windows.DependencyObject source)
        {
            var item = System.Windows.Media.VisualTreeHelper
                .GetParent(source);
            while (item is not null && item is not System.Windows.Controls.ListBoxItem)
                item = System.Windows.Media.VisualTreeHelper.GetParent(item);

            if (item is System.Windows.Controls.ListBoxItem container &&
                container.Content is ConversationLine line &&
                !line.IsDateSeparator && !line.IsSystem &&
                !line.IsRecalled && line.Id > 0)
            {
                if (!_selectedMessageIds.Add(line.Id))
                    _selectedMessageIds.Remove(line.Id);

                UpdateSelectionCount();
                RefreshSelectionVisuals();
            }
        }

        // Swallow the click in selection mode: no selection change,
        // no double-click chain, no attachment activation.
        e.Handled = true;
    }

    /// <summary>M7-01 refinement: the currently open reaction picker
    /// popup (null when closed). A Popup is used instead of a
    /// ContextMenu so the six emojis render as one horizontal row of
    /// full-color glyphs with room for a separate actions section
    /// later; Escape and click-away dismissal are wired explicitly.</summary>
    private System.Windows.Controls.Primitives.Popup? _reactionPopup;

    /// <summary>M7-01 refinement: right-click on a message row opens
    /// the compact horizontal 6-emoji picker (👍 ❤️ 😂 😮 😢 😡).
    /// Selecting an emoji sends the explicit SET; selecting the
    /// viewer's CURRENT emoji sends the explicit REMOVE (the server
    /// never toggles) — removal is communicated via the item's
    /// accessible tooltip, never by appending "(bỏ)" to the row.
    /// Date separators and SYSTEM rows never offer the picker.</summary>
    private void MessagesList_MouseRightButtonUp(
        object sender, MouseButtonEventArgs e)
    {
        if (MessagesList.SelectedItem is not ConversationLine line ||
            line.IsDateSeparator || line.IsSystem ||
            line.Id <= 0 || !_conversationId.HasValue ||
            // M7-02: recalled messages never open the reaction/deletion
            // popup — no reactions, no recall of a recall.
            line.IsRecalled)
        {
            return;
        }

        CloseReactionPopup();

        var popup = new System.Windows.Controls.Primitives.Popup
        {
            PlacementTarget = MessagesList,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade,
        };

        // Reaction row: the six approved emojis in one horizontal
        // row. The Border below is the placeholder for a separate
        // actions section (M7-02+); nothing is added to it now.
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        foreach (string emoji in ReactionPickerEmojis)
        {
            bool isMine = string.Equals(
                line.MyReaction, emoji, StringComparison.Ordinal);

            // M7-01 (Twemoji): the color PNG is the item's content —
            // no TextBlock glyph, no monochrome fallback. A missing
            // asset would surface as an empty item (investigated, not
            // masked): all six pack URIs are verified at build time.
            var image = new System.Windows.Controls.Image
            {
                Width = 24,
                Height = 24,
                Source = new System.Windows.Media.Imaging.BitmapImage(
                    new Uri(ReactionImageSource(emoji)!)),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var item = new System.Windows.Controls.Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 5, 6, 5),
                Margin = new Thickness(1, 0, 1, 0),
                Cursor = Cursors.Hand,
                Child = image,
                // Comfortable click target around the 24 DIP image.
                MinWidth = 36,
                MinHeight = 34,
                Background = isMine
                    ? new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromArgb(0x66, 0xFF, 0xD5, 0x4F))
                    : System.Windows.Media.Brushes.Transparent,
                // Accessible removal hint: the tooltip (and automation
                // name) tells the viewer that clicking their current
                // reaction removes it — no "(bỏ)" text in the row.
                ToolTip = isMine ? "Bỏ biểu cảm này" : "Thả biểu cảm",
            };

            item.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
                isMine ? "Bỏ biểu cảm này" : "Thả biểu cảm");

            string captured = emoji;

            item.MouseLeftButtonUp += async (_, _) =>
            {
                popup.IsOpen = false;

                // Explicit desired state: clicking the current emoji
                // removes; any other emoji sets/replaces.
                bool removing = string.Equals(
                    line.MyReaction, captured, StringComparison.Ordinal);

                await SetReactionAsync(line.Id, removing ? null : captured);
            };

            row.Children.Add(item);
        }

        // Compact popup card: light surface, rounded, subtle border.
        // M7-02: the card is now a vertical StackPanel — the reaction
        // row on top, then a visually separated actions section
        // ("Chọn nhiều tin nhắn" / "Xóa tin nhắn"). The reaction row
        // and the full picker are unchanged.
        var card = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6, 3, 6, 3),
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xD0, 0xD5, 0xDD)),
            BorderThickness = new Thickness(1),
        };

        var cardPanel = new StackPanel();
        card.Child = cardPanel;
        cardPanel.Children.Add(row);

        // ---- M7-02 actions section (below the reaction row) -------
        cardPanel.Children.Add(new System.Windows.Controls.Border
        {
            Height = 1,
            Margin = new Thickness(4, 3, 4, 3),
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xE4, 0xE8, 0xEE)),
        });

        var actionsPanel = new StackPanel();

        var selectManyItem = CreatePopupActionItem("Chọn nhiều tin nhắn");
        selectManyItem.MouseLeftButtonUp += (_, _) =>
        {
            popup.IsOpen = false;
            EnterSelectionMode(line.Id);
        };
        actionsPanel.Children.Add(selectManyItem);

        var deleteItem = CreatePopupActionItem("Xóa tin nhắn");
        deleteItem.MouseLeftButtonUp += async (_, _) =>
        {
            popup.IsOpen = false;
            await ShowSingleDeleteDialogAsync(line);
        };
        actionsPanel.Children.Add(deleteItem);

        cardPanel.Children.Add(actionsPanel);

        // M7-01 (full catalog): the "+" button opens the scrollable
        // full-catalog picker for the SAME message (same line, same
        // set/remove semantics as the quick row). Created after the
        // card so the click handler can swap the card's content.
        var moreButton = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 5, 6, 5),
            Margin = new Thickness(1, 0, 1, 0),
            Cursor = Cursors.Hand,
            MinWidth = 36,
            MinHeight = 34,
            Background = System.Windows.Media.Brushes.Transparent,
            Child = new System.Windows.Controls.TextBlock
            {
                Text = "+",
                FontSize = 18,
                FontWeight = FontWeights.Bold,
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x5F, 0x6B, 0x7A)),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
            ToolTip = "Thêm emoji",
        };

        moreButton.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
            "Thêm emoji");

        moreButton.MouseLeftButtonUp += (_, _) =>
        {
            // Swap the popup content in place: the quick row becomes
            // the full catalog picker for the same message. The popup
            // stays open; Escape and click-away dismissal are
            // unchanged (StaysOpen=false + the card's KeyDown).
            ShowFullPicker(popup, card, line);
        };

        row.Children.Add(moreButton);

        popup.Child = card;

        // Escape dismisses the popup (StaysOpen=false already covers
        // click-away: any mouse press outside the popup closes it).
        card.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
                popup.IsOpen = false;
        };

        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_reactionPopup, popup))
                _reactionPopup = null;
        };

        _reactionPopup = popup;
        popup.IsOpen = true;

        // Focus the card so Escape reaches the KeyDown handler
        // without requiring the user to click inside first.
        card.Focusable = true;
        card.Focus();
    }

    /// <summary>M7-01 (category tabs): short Vietnamese labels for
    /// the picker's category tabs, keyed by the CLDR group name from
    /// <see cref="EmojiCatalog.Groups"/> (order preserved).</summary>
    private static readonly Dictionary<string, string> CategoryTabLabels =
        new(StringComparer.Ordinal)
        {
            ["Smileys & Emotion"] = "Biểu cảm",
            ["People & Body"] = "Người & cử chỉ",
            ["Animals & Nature"] = "Thiên nhiên",
            ["Food & Drink"] = "Ăn uống",
            ["Travel & Places"] = "Du lịch",
            ["Activities"] = "Hoạt động",
            ["Objects"] = "Đồ vật",
            ["Symbols"] = "Ký hiệu",
            ["Flags"] = "Cờ",
        };

    /// <summary>M7-01 (category tabs): swaps the quick-row popup's
    /// content to the tabbed full-catalog picker for the SAME
    /// message. One horizontal tab row (EmojiCatalog.Groups order,
    /// Vietnamese labels), one emoji grid showing ONLY the active
    /// category, and a search box that filters across ALL categories.
    /// Only the active category's entries are materialized in the
    /// list (no per-category grids built up front); virtualization
    /// keeps scrolling instant. Selecting an emoji applies the same
    /// explicit set/remove semantics as the quick row.</summary>
    private void ShowFullPicker(
        System.Windows.Controls.Primitives.Popup popup,
        System.Windows.Controls.Border card,
        ConversationLine line)
    {

        // Keep the popup within the window: cap the picker height and
        // let the popup re-position itself at the same anchor.
        const double pickerWidth = 320;
        const double pickerHeight = 300;

        // M7-01 (clipping fix): tile vs. image are SEPARATE constants.
        // The 24 DIP image sits centered inside a 32 DIP tile, so
        // sub-pixel layout rounding can never clip a glyph edge.
        const double emojiTileSize = 32.0;

        // Column count from COMPLETE tile widths: the grid's outer
        // width is pickerWidth - 12 (card margins) = 308; the thin
        // (4 DIP) vertical scrollbar is reserved INSIDE that width,
        // leaving ~304 of viewport. 304 / 32 = 9.5 → 9 complete
        // columns (reducing the count instead of squeezing tiles).
        const int emojiColumnCount = 9;   // floor((308 - 4) / 32) = 9

        // Shared width: complete tiles only — the tab strip and the
        // tile grid share these exact left/right edges.
        const double sharedGridWidth = emojiColumnCount * emojiTileSize;

        var searchBox = new System.Windows.Controls.TextBox
        {
            Margin = new Thickness(6, 6, 6, 4),
            Padding = new Thickness(4, 3, 4, 3),
            FontSize = 12,
        };

        searchBox.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
            "Tìm emoji");

        // ---- Tab strip: scrollable row + its own horizontal
        // scrollbar (the overflow control) ---------------------------
        // Only the tab strip lives inside this ScrollViewer;
        // HorizontalScrollBarVisibility=Auto shows the scrollbar
        // directly below the tab labels whenever tabs overflow, and
        // the user can DRAG it to reach hidden tabs (including "Cờ").
        // Vertical scrolling is disabled — the strip never wraps.
        var tabsHost = new System.Windows.Controls.ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            // Same width as the emoji tile grid (excluding the grid's
            // vertical scrollbar); left-aligned so both edges line up.
            Width = sharedGridWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var tabsPanel = new StackPanel { Orientation = Orientation.Horizontal };

        tabsHost.Content = tabsPanel;

        // M7-01 (thin scrollbars, regression fix): orientation-
        // SPECIFIC styles applied explicitly to the realized ScrollBar
        // instances. The previous single style set Width=4 on every
        // ScrollBar and hard-coded a vertical Track, which squeezed
        // the tab strip's horizontal scrollbar into a 4 DIP wide
        // sliver with a vertical (non-functional) Track — it visually
        // disappeared. Vertical style → emoji grid scrollbar (4 DIP
        // wide); horizontal style → tab strip scrollbar (4 DIP tall).
        // Global app scrollbar styles are untouched.
        var pickerPanel = new System.Windows.Controls.StackPanel();
        var thinVertical = EmojiPickerScrollBarStyles.CreateVertical();
        var thinHorizontal = EmojiPickerScrollBarStyles.CreateHorizontal();

        // Templates (and the ScrollViewers' internal ScrollBars) are
        // realized after layout, so the styles are assigned on Loaded.
        void ApplyThinScrollBars(object sender, RoutedEventArgs args)
        {
            EmojiPickerScrollBarStyles.Apply(
                pickerPanel, thinVertical, thinHorizontal);
        }

        // ---- Emoji grid: ONLY the active category ------------------
        var categoryList = new System.Windows.Controls.ListBox
        {
            Margin = new Thickness(6, 0, 6, 6),
            BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            Width = pickerWidth - 12,
            Height = pickerHeight - 68,
        };

        // Virtualization keeps scrolling instant: containers (and
        // their images) are realized only for the visible viewport.
        System.Windows.Controls.VirtualizingPanel.SetIsVirtualizing(
            categoryList, true);
        System.Windows.Controls.VirtualizingPanel.SetVirtualizationMode(
            categoryList,
            System.Windows.Controls.VirtualizationMode.Recycling);
        categoryList.SetValue(System.Windows.Controls.ScrollViewer.HorizontalScrollBarVisibilityProperty,
            ScrollBarVisibility.Disabled);

        // Each emoji item: its color PNG via the shared converter
        // (same mapping as the badge — image decoded only when the
        // item's container is realized, not for the whole catalog).
        categoryList.ItemTemplate = CreateEmojiItemTemplate();

        // Emoji grid: a uniformly sized wrap grid so the picker stays
        // compact. Vertical scrolling stays INSIDE this list; each
        // category is its own item source, so scrolling can never
        // continue into the next category. The tile size matches the
        // shared width math above (9 columns × 32 DIP).
        categoryList.ItemsPanel = ItemsPanelTemplateForGrid(emojiTileSize);

        // ---- State --------------------------------------------------
        // The active category tab (null while a search is showing).
        string? activeCategory = CategoryTabLabels.Keys.First();

        // The category selected before a search started, restored
        // when the query is cleared.
        string? categoryBeforeSearch = null;

        // The current search query (empty = browsing by tab).
        string filterText = string.Empty;

        // Tab buttons by category name, for highlight + scrolling.
        var tabButtons = new Dictionary<string, System.Windows.Controls.Border>(
            StringComparer.Ordinal);

        // Applies the current mode (search vs. active category) to
        // the grid. Only the visible entries are materialized.
        void ApplyItemsSource()
        {
            IEnumerable<EmojiCatalog.EmojiEntry> entries;

            if (filterText.Length > 0)
            {
                // Search spans ALL categories, not just the active tab.
                entries = EmojiCatalog.Entries.Where(entry =>
                    entry.Name.Contains(filterText, StringComparison.OrdinalIgnoreCase)
                    || entry.Keywords.Contains(filterText, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                entries = EmojiCatalog.Entries.Where(
                    entry => string.Equals(
                        entry.Group, activeCategory, StringComparison.Ordinal));
            }

            // A fresh List + direct ItemsSource (no grouping view):
            // the previous crash (CollectionView NRE / StaticResource
            // XamlParseException) cannot recur because no
            // GroupDescription and no XamlReader template is used.
            categoryList.ItemsSource = entries.ToList();
            categoryList.ScrollIntoView(categoryList.Items.Count > 0
                ? categoryList.Items[0]
                : categoryList);
            categoryList.SelectedIndex = -1;

            // Switching tabs always restarts the grid at the top.
            if (categoryList.Items.Count > 0)
                categoryList.ScrollIntoView(categoryList.Items[0]);
            categoryList.UpdateLayout();
            if (categoryList.Items.Count > 0)
                categoryList.ScrollIntoView(categoryList.Items[0]);
        }

        // Highlights the active tab and scrolls it into view inside
        // the tab header (without changing the selected category).
        void HighlightTab(string category)
        {
            foreach (KeyValuePair<string, System.Windows.Controls.Border> pair in tabButtons)
            {
                bool isActive = string.Equals(pair.Key, category, StringComparison.Ordinal);

                pair.Value.Background = isActive
                    ? new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0xFF, 0xD5, 0x4F))
                    : System.Windows.Media.Brushes.Transparent;
            }

            if (tabButtons.TryGetValue(category, out System.Windows.Controls.Border? button))
                button.BringIntoView();
        }

        // Build one tab per catalog group (EmojiCatalog.Groups order).
        foreach (string group in EmojiCatalog.Groups)
        {
            string label = CategoryTabLabels.TryGetValue(group, out string? vietnamese)
                ? vietnamese
                : group;

            var tab = new System.Windows.Controls.Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 2, 0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Top,
                Background = System.Windows.Media.Brushes.Transparent,
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x5F, 0x6B, 0x7A)),
                    VerticalAlignment = VerticalAlignment.Center,
                    // Never wrap onto a second row.
                    TextWrapping = TextWrapping.NoWrap,
                },
            };

            tab.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
                label);

            string captured = group;

            tab.MouseLeftButtonUp += (_, _) =>
            {
                // Leaving search mode restores tab browsing.
                filterText = string.Empty;
                searchBox.Text = string.Empty;
                activeCategory = captured;
                HighlightTab(captured);
                ApplyItemsSource();
            };

            tabButtons[group] = tab;
            tabsPanel.Children.Add(tab);
        }

        categoryList.MouseLeftButtonUp += async (_, _) =>
        {
            if (categoryList.SelectedItem is not EmojiCatalog.EmojiEntry selected)
                return;

            popup.IsOpen = false;

            // Same explicit desired-state semantics as the quick row:
            // clicking the viewer's CURRENT emoji removes it; any
            // other catalog emoji sets/replaces.
            bool removing = string.Equals(
                line.MyReaction, selected.ReactionId, StringComparison.Ordinal);

            await SetReactionAsync(line.Id, removing ? null : selected.ReactionId);
        };

        searchBox.TextChanged += (_, _) =>
        {
            string query = searchBox.Text.Trim();

            if (query.Length > 0)
            {
                // Entering search: remember the tab to restore later.
                if (filterText.Length == 0)
                    categoryBeforeSearch = activeCategory;

                filterText = query;
            }
            else
            {
                // Clearing the query restores the pre-search category.
                filterText = string.Empty;
                activeCategory = categoryBeforeSearch ?? activeCategory;
                categoryBeforeSearch = null;
                HighlightTab(activeCategory);
            }

            ApplyItemsSource();
        };

        var panel = pickerPanel;
        panel.Children.Add(searchBox);
        panel.Children.Add(tabsHost);
        panel.Children.Add(categoryList);

        // Assign the thin styles once the internal ScrollBars exist
        // (first layout), and again whenever the popup re-opens —
        // template realization timing differs between the two.
        panel.Loaded += ApplyThinScrollBars;

        card.Child = panel;

        // Default tab: "Biểu cảm" (first catalog group), grid at top.
        HighlightTab(activeCategory);
        ApplyItemsSource();

        // Focus the search box so typing filters immediately; Escape
        // still reaches the card's KeyDown (bubbling from the box).
        searchBox.Focus();
    }

    /// <summary>M7-01 (full catalog): the emoji item template — a
    /// 24 DIP color PNG per item, resolved through the shared
    /// converter (same source as the badge chips). M7-01 P0 fix: the
    /// template is built in CODE with the converter instance bound
    /// directly — a XamlReader-parsed template cannot resolve
    /// {StaticResource} keys from the view's resource dictionary
    /// (fresh parse context), which crashed template realization
    /// with XamlParseException. M7-01 (clipping fix): the image is
    /// centered BOTH ways inside its 32 DIP tile and uses
    /// Stretch=Uniform so no glyph edge is ever clipped.</summary>
    private static System.Windows.DataTemplate CreateEmojiItemTemplate()
    {
        var imageFactory = new System.Windows.FrameworkElementFactory(
            typeof(System.Windows.Controls.Image));
        imageFactory.SetValue(System.Windows.Controls.Image.WidthProperty, 24.0);
        imageFactory.SetValue(System.Windows.Controls.Image.HeightProperty, 24.0);
        imageFactory.SetValue(System.Windows.Controls.Image.StretchProperty,
            System.Windows.Media.Stretch.Uniform);
        imageFactory.SetValue(
            System.Windows.FrameworkElement.HorizontalAlignmentProperty,
            HorizontalAlignment.Center);
        imageFactory.SetValue(
            System.Windows.FrameworkElement.VerticalAlignmentProperty,
            VerticalAlignment.Center);
        imageFactory.SetBinding(
            System.Windows.Controls.Image.SourceProperty,
            new System.Windows.Data.Binding
            {
                Path = new System.Windows.PropertyPath("ReactionId"),
                Converter = new ReactionEmojiSourceConverter(),
                ConverterParameter = null,
            });

        return new System.Windows.DataTemplate { VisualTree = imageFactory };
    }

    /// <summary>M7-01 (full catalog): the emoji items panel — a
    /// uniformly sized wrap grid so the picker stays compact. The
    /// tile size is the SAME constant the tab strip width is derived
    /// from, so the strip and the grid share their edges.</summary>
    private static System.Windows.Controls.ItemsPanelTemplate ItemsPanelTemplateForGrid(
        double tileSize)
    {
        string xaml =
            "<ItemsPanelTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
            + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>"
            + $"<WrapPanel ItemWidth='{tileSize.ToString(System.Globalization.CultureInfo.InvariantCulture)}'"
            + $" ItemHeight='{tileSize.ToString(System.Globalization.CultureInfo.InvariantCulture)}'/>"
            + "</ItemsPanelTemplate>";

        return (System.Windows.Controls.ItemsPanelTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
    }

    /// <summary>M7-01 refinement: closes the reaction picker popup if
    /// it is open (conversation switch, new popup, view unload).</summary>
    private void CloseReactionPopup()
    {
        if (_reactionPopup is { IsOpen: true } popup)
            popup.IsOpen = false;

        _reactionPopup = null;
    }

    // ------------------------------------------------------------------
    // M7-02: message deletion (single + bulk)
    // ------------------------------------------------------------------

    /// <summary>M7-02: builds one compact action row of the right-click
    /// popup (hover highlight, hand cursor, Vietnamese label).</summary>
    private static System.Windows.Controls.Border CreatePopupActionItem(
        string label)
    {
        var item = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(2, 1, 2, 1),
            Cursor = Cursors.Hand,
            Background = System.Windows.Media.Brushes.Transparent,
            Child = new System.Windows.Controls.TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x33, 0x3B, 0x45)),
            },
        };

        item.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
            label);

        item.MouseEnter += (_, _) => item.Background =
            new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xF0, 0xF3, 0xF7));
        item.MouseLeave += (_, _) => item.Background =
            System.Windows.Media.Brushes.Transparent;

        return item;
    }

    /// <summary>M7-02 (dialog redesign): single-message deletion
    /// confirmation. Own message → both option cards; another user's
    /// message → only "Xóa ở phía bạn" (the unavailable card is
    /// hidden, never shown disabled). Radio-card selection does NOT
    /// delete — only the explicit "Xóa" footer button does. Hủy,
    /// Escape and window close mutate nothing. Duplicate submissions
    /// are prevented by the shared _deletionPending guard.</summary>
    private async Task ShowSingleDeleteDialogAsync(ConversationLine line)
    {
        if (_deletionPending || !_conversationId.HasValue)
            return;

        await ShowDeleteDialogCoreAsync(
            title: "Xóa tin nhắn",
            instruction: "Chọn cách xóa tin nhắn:",
            allowForEveryone: line.IsOwn,
            count: 1,
            getMessageIds: () => new[] { line.Id });
    }

    /// <summary>M7-02 (dialog redesign): builds the shared modern
    /// deletion dialog — radio option cards + a right-aligned
    /// Hủy/Xóa footer. Both the single and bulk flows render through
    /// this method so the design stays identical. Returns when the
    /// dialog closes; the deletion (if confirmed) has already run.</summary>
    private async Task ShowDeleteDialogCoreAsync(
        string title,
        string instruction,
        bool allowForEveryone,
        int count,
        Func<IReadOnlyList<long>> getMessageIds,
        Action? onDeleted = null)
    {
        var dialog = new System.Windows.Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Owner = Window.GetWindow(this),
            Background = (System.Windows.Media.Brush)FindResource("ListBackgroundBrush"),
        };

        // Escape and title-bar close cancel without mutating anything.
        // Enter is NOT wired to the destructive action.
        dialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
                dialog.DialogResult = false;
        };

        var root = new System.Windows.Controls.Border
        {
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(10),
            Background = (System.Windows.Media.Brush)FindResource("ListBackgroundBrush"),
        };

        var panel = new StackPanel();

        // ---- Title -------------------------------------------------
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = title,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = (System.Windows.Media.Brush)FindResource("PrimaryTextBrush"),
            Margin = new Thickness(0, 0, 0, 12),
        });

        // ---- Instruction -------------------------------------------
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = instruction,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
            Margin = new Thickness(0, 0, 0, 12),
        });

        // ---- Option cards (one RadioButton group) -------------------
        string groupName = $"deleteMode_{Guid.NewGuid():N}";

        var forMeCard = CreateDeleteOptionCard(
            groupName, "Xóa ở phía bạn",
            "Tin nhắn sẽ chỉ bị xóa ở phía bạn.");
        forMeCard.Radio.IsChecked = true; // default selection
        // Vertical gap between the two option cards (StackPanel
        // children are flush by default).
        forMeCard.Border.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(forMeCard.Border);

        System.Windows.Controls.RadioButton? everyoneRadio = null;

        if (allowForEveryone)
        {
            var everyoneCard = CreateDeleteOptionCard(
                groupName, "Xóa đối với mọi người",
                "Tin nhắn sẽ được thu hồi đối với tất cả thành viên trong cuộc trò chuyện.");
            everyoneRadio = everyoneCard.Radio;
            panel.Children.Add(everyoneCard.Border);
        }

        // ---- Footer: Hủy + Xóa, right-aligned -----------------------
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };

        var cancelButton = new System.Windows.Controls.Button
        {
            Content = "Hủy",
            MinWidth = 88,
            Height = 36,
            Margin = new Thickness(0, 0, 10, 0),
            Cursor = Cursors.Hand,
            Background = (System.Windows.Media.Brush)FindResource("SecondaryButtonBackgroundBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryButtonForegroundBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("SecondaryButtonBorderBrush"),
            BorderThickness = new Thickness(1),
            FontWeight = FontWeights.Normal,
        };
        cancelButton.Click += (_, _) => dialog.DialogResult = false;

        var deleteButton = new System.Windows.Controls.Button
        {
            Content = "Xóa",
            MinWidth = 88,
            Height = 36,
            Cursor = Cursors.Hand,
            // Application accent blue (theme-aware) instead of the
            // previous hardcoded red — matches the app's primary
            // action color in both Light and Dark modes.
            Background = (System.Windows.Media.Brush)FindResource("AccentBrush"),
            Foreground = System.Windows.Media.Brushes.White,
            BorderThickness = new Thickness(0),
            FontWeight = FontWeights.SemiBold,
        };

        // WPF Button has no CornerRadius property — round both footer
        // buttons through a minimal ControlTemplate (8 DIP).
        RoundButtonCorners(cancelButton, 8);
        RoundButtonCorners(deleteButton, 8);
        deleteButton.Click += async (_, _) =>
        {
            if (_deletionPending)
                return; // duplicate-submission guard

            bool forEveryone = everyoneRadio is not null
                && everyoneRadio.IsChecked == true;

            dialog.DialogResult = true;

            await DeleteMessagesCoreAsync(
                _conversationId!.Value, getMessageIds(),
                forEveryone ? "for_everyone" : "for_me");

            // Bulk flow: leave selection mode (and restore the
            // composer) once the deletion request has been applied.
            // The callback runs regardless of per-target outcome —
            // failures are surfaced in StatusText and the selection
            // stays available inside the dialog's caller contract.
            onDeleted?.Invoke();
        };

        footer.Children.Add(cancelButton);
        footer.Children.Add(deleteButton);
        panel.Children.Add(footer);

        root.Child = panel;
        dialog.Content = root;
        dialog.ShowDialog();
    }

    /// <summary>M7-02 (dialog redesign): one selectable option card —
    /// a circular RadioButton on the left, option title and short
    /// consequence text on the right. Clicking ANYWHERE inside the
    /// card selects it (never deletes). Selected: light blue
    /// background + accent border; hover: subtle highlight. Colors
    /// come from theme resources so both Light and Dark modes work;
    /// the selected background is a fixed light blue tint that stays
    /// readable on both themes.</summary>
    private static (System.Windows.Controls.Border Border,
        System.Windows.Controls.RadioButton Radio) CreateDeleteOptionCard(
        string groupName, string optionTitle, string description)
    {
        var radio = new System.Windows.Controls.RadioButton
        {
            GroupName = groupName,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
        };

        var textStack = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
        textStack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = optionTitle,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        textStack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = description,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        });

        // ONE grid with the column definitions ON THE GRID THAT OWNS
        // THE CHILDREN. The previous version declared the columns on
        // an outer wrapper grid while radio/textStack were assigned
        // columns on this inner grid (which had none) — both children
        // collapsed into column 0 and the radio overlapped the title.
        var contentGrid = new System.Windows.Controls.Grid();
        contentGrid.ColumnDefinitions.Add(
            new System.Windows.Controls.ColumnDefinition
            { Width = System.Windows.GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(
            new System.Windows.Controls.ColumnDefinition
            { Width = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) });
        System.Windows.Controls.Grid.SetColumn(radio, 0);
        contentGrid.Children.Add(radio);
        System.Windows.Controls.Grid.SetColumn(textStack, 1);
        contentGrid.Children.Add(textStack);

        var card = new System.Windows.Controls.Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(0x00, 0, 0, 0)),
            Child = contentGrid,
        };

        // The card's visual states are driven by the radio's checked
        // state; clicking anywhere in the card checks the radio.
        card.MouseLeftButtonUp += (_, _) => radio.IsChecked = true;
        card.MouseEnter += (_, _) =>
        {
            if (radio.IsChecked != true)
                card.Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(0x14, 0x39, 0x78, 0xF6));
        };
        card.MouseLeave += (_, _) =>
        {
            if (radio.IsChecked != true)
                card.Background = System.Windows.Media.Brushes.Transparent;
        };
        radio.Checked += (_, _) =>
        {
            card.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xEF, 0xF6, 0xFF));
            card.BorderBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x39, 0x78, 0xF6));
        };
        radio.Unchecked += (_, _) =>
        {
            card.Background = System.Windows.Media.Brushes.Transparent;
            card.BorderBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xD0, 0xD5, 0xDD));
        };

        // Initial (unselected) border.
        card.BorderBrush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0xD0, 0xD5, 0xDD));

        return (card, radio);
    }

    /// <summary>M7-02 (dialog fix): rounds a button's corners via a
    /// minimal ControlTemplate — WPF Button has no CornerRadius
    /// property of its own. The template binds Background and
    /// BorderBrush back to the templated button so the colors set on
    /// the button (theme brushes, accent) keep working.</summary>
    private static void RoundButtonCorners(
        System.Windows.Controls.Button button, double radius)
    {
        var border = new System.Windows.FrameworkElementFactory(
            typeof(System.Windows.Controls.Border));
        border.SetValue(System.Windows.Controls.Border.CornerRadiusProperty,
            new System.Windows.CornerRadius(radius));
        border.SetBinding(
            System.Windows.Controls.Border.BackgroundProperty,
            new System.Windows.Data.Binding("Background")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(
                    System.Windows.Data.RelativeSourceMode.TemplatedParent),
            });
        border.SetBinding(
            System.Windows.Controls.Border.BorderBrushProperty,
            new System.Windows.Data.Binding("BorderBrush")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(
                    System.Windows.Data.RelativeSourceMode.TemplatedParent),
            });
        border.SetValue(
            System.Windows.Controls.Border.BorderThicknessProperty,
            new System.Windows.Thickness(1));

        var presenter = new System.Windows.FrameworkElementFactory(
            typeof(System.Windows.Controls.ContentPresenter));
        presenter.SetValue(
            System.Windows.Controls.ContentPresenter.MarginProperty,
            new System.Windows.Thickness(10, 0, 10, 0));
        presenter.SetValue(
            System.Windows.FrameworkElement.HorizontalAlignmentProperty,
            HorizontalAlignment.Center);
        presenter.SetValue(
            System.Windows.FrameworkElement.VerticalAlignmentProperty,
            VerticalAlignment.Center);

        border.AppendChild(presenter);

        button.Template = new System.Windows.Controls.ControlTemplate
        {
            TargetType = typeof(System.Windows.Controls.Button),
            VisualTree = border,
        };
    }

    /// <summary>M7-02: shared deletion request guard — one deletion
    /// request at a time (single or bulk), preventing duplicate
    /// submissions while one is pending.</summary>
    private bool _deletionPending;

    /// <summary>M7-02: sends the batch deletion request and applies
    /// the result. Idempotent on the server; the UI only mutates
    /// after a successful ACK. Failures surface in StatusText and
    /// keep the state untouched (bulk selection stays available for
    /// retry).</summary>
    private async Task DeleteMessagesCoreAsync(
        long conversationId,
        IReadOnlyList<long> messageIds,
        string mode)
    {
        if (_deletionPending)
            return;

        _deletionPending = true;

        try
        {
            Contracts.MessagesDeleteResult result = await _connection.DeleteMessagesAsync(
                conversationId, messageIds, mode);

            if (!result.Success)
            {
                StatusText.Text = DeleteErrorToVietnamese(result.ErrorCode);
                return;
            }

            if (mode == "for_everyone")
            {
                // Recall: replace every deleted row in place with the
                // neutral placeholder (stable id + position kept).
                foreach (long id in result.DeletedIds)
                    ApplyRecalledState(id);
            }
            else
            {
                // Delete for me: the messages disappear from THIS
                // account's view only.
                foreach (long id in result.DeletedIds)
                    RemoveLineByMessageId(id);
            }

            StatusText.Text = "";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Không thể xóa tin nhắn. Vui lòng thử lại.";
            System.Diagnostics.Debug.WriteLine(
                $"DeleteMessagesAsync failed: {ex.Message}");
        }
        finally
        {
            _deletionPending = false;
        }
    }

    /// <summary>M7-02: Vietnamese text for deletion error codes
    /// (generic codes only — mirrors HideErrorToVietnamese).</summary>
    private string DeleteErrorToVietnamese(string errorCode) => errorCode switch
    {
        "unauthorized" => "Bạn cần đăng nhập để xóa tin nhắn.",
        "invalid_request" => "Yêu cầu xóa không hợp lệ.",
        "conversation_not_found" => "Không tìm thấy cuộc trò chuyện.",
        "not_member" => "Bạn không thể xóa tin nhắn trong cuộc trò chuyện này.",
        "message_not_found" => "Một hoặc nhiều tin nhắn không còn tồn tại.",
        "forbidden" => "Bạn chỉ có thể thu hồi tin nhắn của chính mình.",
        _ => "Không thể xóa tin nhắn. Vui lòng thử lại.",
    };

    /// <summary>M7-02: replaces one message row in place with the
    /// recalled placeholder (stable id, chronological position and
    /// sender header kept; content, attachment and reactions
    /// cleared). Idempotent — an already-recalled row is a no-op.</summary>
    private void ApplyRecalledState(long messageId)
    {
        int index = FindLineIndexByMessageId(messageId);
        if (index < 0)
            return;

        ConversationLine current = _messages[index];

        if (current.IsRecalled)
            return;

        _messages[index] = current with
        {
            Text = "Tin nhắn đã được thu hồi",
            IsAttachment = false,
            AttachmentCard = null,
            MyReaction = null,
            ReactionCounts = null,
            IsRecalled = true,
        };
    }

    /// <summary>M7-02: removes one message row from the list (delete
    /// for me). Date separators around it are re-normalized.</summary>
    private void RemoveLineByMessageId(long messageId)
    {
        int index = FindLineIndexByMessageId(messageId);
        if (index < 0)
            return;

        _knownMessageIds.Remove(messageId);
        _messages.RemoveAt(index);
        NormalizeDateSeparators();
    }

    // ------------------------------------------------------------------
    // M7-02: multiple-message selection mode
    // ------------------------------------------------------------------

    /// <summary>M7-02: ids of the messages selected in selection mode
    /// (stable MessageIds — never list indices).</summary>
    private readonly HashSet<long> _selectedMessageIds = new();

    /// <summary>M7-02: true while selection mode is active (the
    /// composer is replaced by the selection toolbar).</summary>
    private bool _selectionMode;

    /// <summary>M7-02: the selection toolbar (built once, swapped in
    /// place of the composer).</summary>
    private System.Windows.Controls.Border? _selectionToolbar;

    /// <summary>M7-02: the "Đã chọn N tin nhắn" label of the
    /// toolbar.</summary>
    private System.Windows.Controls.TextBlock? _selectionCountText;

    /// <summary>M7-02: the Xóa button — disabled when nothing is
    /// selected.</summary>
    private System.Windows.Controls.Button? _selectionDeleteButton;

    /// <summary>M7-02: enters selection mode with the popup's message
    /// pre-selected. The composer area is temporarily replaced by the
    /// selection toolbar; the draft and pending attachments are
    /// preserved (they are only hidden, never cleared).</summary>
    private void EnterSelectionMode(long initialMessageId)
    {
        if (_selectionMode || !_conversationId.HasValue)
            return;

        _selectionMode = true;
        _selectedMessageIds.Clear();
        _selectedMessageIds.Add(initialMessageId);

        BuildSelectionToolbar();

        // Swap the composer out (visibility only — the draft text and
        // pending attachments stay intact).
        ComposerPanel.Visibility = Visibility.Collapsed;
        _selectionToolbar!.Visibility = Visibility.Visible;

        RefreshSelectionVisuals();
        UpdateSelectionCount();
    }

    /// <summary>M7-02: exits selection mode and restores the composer
    /// (draft + pending attachments untouched). Clears the selection
    /// highlight.</summary>
    private void ExitSelectionMode()
    {
        _selectionMode = false;
        _selectedMessageIds.Clear();

        if (_selectionToolbar is not null)
            _selectionToolbar.Visibility = Visibility.Collapsed;
        ComposerPanel.Visibility = Visibility.Visible;

        RefreshSelectionVisuals();
    }

    /// <summary>M7-02: builds the selection toolbar once —
    /// "Đã chọn N tin nhắn" + "Xóa" + "Hủy".</summary>
    private void BuildSelectionToolbar()
    {
        if (_selectionToolbar is not null)
            return;

        _selectionCountText = new System.Windows.Controls.TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0),
        };

        _selectionDeleteButton = new System.Windows.Controls.Button
        {
            Content = "Xóa",
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 6, 0),
        };

        _selectionDeleteButton.Click += async (_, _) => await ShowBulkDeleteDialogAsync();

        var cancel = new System.Windows.Controls.Button
        {
            Content = "Hủy",
            Padding = new Thickness(12, 5, 12, 5),
        };
        cancel.Click += (_, _) => ExitSelectionMode();

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        panel.Children.Add(_selectionCountText);
        panel.Children.Add(_selectionDeleteButton);
        panel.Children.Add(cancel);

        _selectionToolbar = new System.Windows.Controls.Border
        {
            Padding = new Thickness(6, 4, 6, 4),
            CornerRadius = new CornerRadius(8),
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xF0, 0xF3, 0xF7)),
            Child = panel,
            Visibility = Visibility.Collapsed,
        };

        // The toolbar occupies the composer's slot in the XAML grid
        // (same row) — find the composer's parent and insert there.
        if (ComposerPanel.Parent is System.Windows.Controls.Panel host)
        {
            int index = host.Children.IndexOf(ComposerPanel);
            host.Children.Insert(index, _selectionToolbar);
        }
    }

    /// <summary>M7-02: updates "Đã chọn N tin nhắn" and the Xóa
    /// enabled state (disabled at zero valid selections).</summary>
    private void UpdateSelectionCount()
    {
        if (_selectionCountText is null || _selectionDeleteButton is null)
            return;

        int count = _selectedMessageIds.Count;

        _selectionCountText.Text = count == 1
            ? "Đã chọn 1 tin nhắn"
            : $"Đã chọn {count} tin nhắn";

        _selectionDeleteButton.IsEnabled = count > 0;
    }

    /// <summary>M7-02 (selection indicators): mirrors the selection
    /// state into each eligible row's per-row properties (line
    /// objects are replaced, never mutated, so WPF re-renders) and
    /// refreshes the list. Two INDEPENDENT mirrors:
    /// <see cref="ConversationLine.IsSelectionIndicatorVisible"/> =
    /// (selection mode active AND row eligible) — drives the
    /// indicator's Visibility, so a deselected message keeps its
    /// (empty) circle; <see cref="ConversationLine.IsSelected"/> =
    /// that AND actually in <see cref="_selectedMessageIds"/> —
    /// drives IsChecked (blue dot) only. Ineligible rows (date
    /// separators, SYSTEM notifications, recalled placeholders)
    /// always get both = false.</summary>
    private void RefreshSelectionVisuals()
    {
        for (int i = 0; i < _messages.Count; i++)
        {
            ConversationLine row = _messages[i];

            bool eligible = _selectionMode &&
                !row.IsDateSeparator && !row.IsSystem &&
                !row.IsRecalled && row.Id > 0;

            bool indicatorVisible = eligible;
            bool selected = eligible && _selectedMessageIds.Contains(row.Id);

            if (row.IsSelectionIndicatorVisible != indicatorVisible ||
                row.IsSelected != selected)
            {
                _messages[i] = row with
                {
                    IsSelectionIndicatorVisible = indicatorVisible,
                    IsSelected = selected,
                };
            }
        }

        MessagesList.Items.Refresh();
    }

    /// <summary>M7-02: bulk-deletion confirmation. The available
    /// options come from the COMPLETE selection: all-own → both
    /// modes; any other-owner message → "Xóa ở phía bạn" only (never
    /// a mixed "for_everyone"). Renders through the shared modern
    /// radio-card dialog.</summary>
    private async Task ShowBulkDeleteDialogAsync()
    {
        if (_deletionPending || !_conversationId.HasValue)
            return;

        // Snapshot the selection; only ids still present in the list
        // are deletable (a selected message may have been recalled or
        // removed meanwhile — reconcile with the current state).
        var ids = _selectedMessageIds
            .Where(id => FindLineIndexByMessageId(id) >= 0)
            .ToList();

        if (ids.Count == 0)
            return;

        bool allOwn = ids.All(id =>
        {
            int index = FindLineIndexByMessageId(id);
            return index >= 0 && _messages[index].IsOwn;
        });

        int count = ids.Count;

        await ShowDeleteDialogCoreAsync(
            title: count == 1 ? "Xóa 1 tin nhắn" : $"Xóa {count} tin nhắn",
            instruction: "Chọn cách xóa tin nhắn:",
            allowForEveryone: allOwn,
            count: count,
            getMessageIds: () => ids,
            onDeleted: ExitSelectionMode);
    }

    /// <summary>M7-02: handles the "messages.deleted" push — replaces
    /// the recalled row in place. Idempotent; guarded against pushes
    /// for other conversations and post-switch arrivals. Called by
    /// ChatWindow when the connection delivers the push.</summary>
    public void HandleMessageDeleted(long conversationId, long messageId)
    {
        if (_selectionMode)
        {
            // A selected message was recalled by someone (its sender):
            // reconcile the selection with the updated state.
            _selectedMessageIds.Remove(messageId);
            UpdateSelectionCount();
        }

        if (conversationId != _conversationId)
            return;

        ApplyRecalledState(messageId);
    }

    /// <summary>M7-01: sends the explicit set/remove request for one
    /// message and applies the ACK summary in place. Shared by the
    /// picker and the chip toggle.</summary>
    private async Task SetReactionAsync(long messageId, string? emoji)
    {
        if (_reactionPending || !_conversationId.HasValue)
            return;

        _reactionPending = true;

        try
        {
            Contracts.ReactionResult result = await _connection.SetReactionAsync(
                _conversationId.Value, messageId, emoji);

            if (!result.Success)
            {
                StatusText.Text = ErrorToVietnamese(
                    result.ErrorCode, result.Message);
                return;
            }

            // The ACK carries the shared counts + the caller's own
            // emoji after the commit. The actor is excluded from the
            // server's push, so no double-count from ACK + push.
            ApplyReactionSummary(
                result.MessageId, result.Counts, result.MyEmoji);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không cập nhật được biểu cảm. Vui lòng thử lại.";
        }
        finally
        {
            _reactionPending = false;
        }
    }

    /// <summary>Round 5 issue 3 / Round 6 issue 5: uploads ALL pending
    /// attachments when the user clicks Gửi. Each file is uploaded
    /// independently with its OWN operationId (idempotent retries);
    /// a failed file is KEPT pending for retry while successful ones
    /// are removed — partial success is reported accurately, never
    /// claimed as full success. The sender's history is reloaded once
    /// at the end if at least one file was committed.</summary>
    private async Task SendPendingAttachmentAsync()
    {
        if (_pendingAttachments.Count == 0 || !_conversationId.HasValue)
            return;

        // Disable duplicate Send submissions while the uploads are in
        // flight.
        _sending = true;
        SendButton.IsEnabled = false;
        AttachButton.IsEnabled = false;

        var succeeded = new List<PendingAttachment>();
        var failed = new List<PendingAttachment>();
        string? lastError = null;
        int total = _pendingAttachments.Count;

        try
        {
            // Snapshot: removing succeeded files mutates the
            // collection while we iterate.
            var queue = _pendingAttachments.ToList();

            for (int i = 0; i < queue.Count; i++)
            {
                PendingAttachment pending = queue[i];
                StatusText.Text = $"Đang gửi ({i + 1}/{total}): {pending.FileName}";

                string? error = await UploadOneAttachmentAsync(pending);

                if (error is null)
                {
                    succeeded.Add(pending);
                }
                else
                {
                    failed.Add(pending);
                    lastError = error;
                }
            }

            // Remove ONLY the successfully committed files; failed
            // ones stay pending for retry (with their operationIds
            // preserved for idempotency).
            foreach (PendingAttachment done in succeeded)
                _pendingAttachments.Remove(done);

            UpdatePendingAttachmentBar();

            if (failed.Count == 0)
            {
                StatusText.SetResourceReference(
                    System.Windows.Controls.TextBlock.ForegroundProperty,
                    "SuccessAccentBrush");
                StatusText.Text = succeeded.Count == 1
                    ? $"Đã gửi tệp đính kèm: {succeeded[0].FileName}."
                    : $"Đã gửi {succeeded.Count} tệp đính kèm.";
            }
            else if (succeeded.Count > 0)
            {
                // Partial success — reported accurately.
                StatusText.Text =
                    $"Đã gửi {succeeded.Count}/{total} tệp. " +
                    $"{failed.Count} tệp thất bại: {lastError}";
            }
            else
            {
                StatusText.Text = lastError ?? "Không tải lên được tệp. Vui lòng thử lại.";
            }

            if (succeeded.Count > 0)
            {
                // Reload once so the committed attachment messages
                // appear in the sender's own list.
                await LoadHistoryAsync(older: false);
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException ||
            ex is SocketException ||
            ex is EndOfStreamException)
        {
            // Retryable failure: pending files (with their operationIds)
            // are kept; never show success.
            StatusText.Text = "Không tải lên được tệp. Vui lòng thử lại.";
        }
        finally
        {
            _sending = false;
            AttachButton.IsEnabled = _connection.IsConnected;
            SendButton.IsEnabled = _connection.IsConnected;
            MessageTextBox.Focus();
        }
    }

    /// <summary>Uploads ONE pending attachment through the existing
    /// single-file protocol (token → TLS stream → committed status).
    /// Returns null on success, or a Vietnamese error message on
    /// failure. The file's operationId is assigned at its first
    /// attempt and preserved across retries so the server's
    /// idempotency path never duplicates the message.</summary>
    private async Task<string?> UploadOneAttachmentAsync(
        PendingAttachment pending)
    {
        // Revalidate before sending: the file may have been deleted,
        // moved or modified since it was staged.
        FileInfo info;
        try
        {
            info = new FileInfo(pending.FullPath);
        }
        catch (IOException)
        {
            pending.MarkFailed("Không đọc được tệp.");
            return $"{pending.FileName}: không đọc được tệp.";
        }

        if (!info.Exists)
        {
            pending.MarkFailed("Tệp không còn tồn tại.");
            return $"{pending.FileName}: tệp không còn tồn tại.";
        }

        if (info.Length < 1 || info.Length > FileTransferLimits.MaxAttachmentBytes)
        {
            pending.MarkFailed("Kích thước không hợp lệ (1 B – 100 MB).");
            return $"{pending.FileName}: kích thước không hợp lệ (1 B – 100 MB).";
        }

        // R7-02 (UP11): a retry reuses the SAME operationId — reset the
        // visual state only, never the idempotency token.
        pending.ResetForRetry();

        try
        {
            pending.OperationId ??= Guid.NewGuid();

            Contracts.FileTokenResult token =
                await _connection.RequestAttachmentUploadTokenAsync(
                    _conversationId!.Value, pending.FileName, info.Length,
                    pending.OperationId.Value);

            if (!token.Success || token.TransferToken is null)
            {
                pending.MarkFailed(FileTokenErrorToVietnamese(
                    token.ErrorCode, token.Message));
                return FileTokenErrorToVietnamese(token.ErrorCode, token.Message);
            }

            // Streamed in 64 KB chunks by the transfer client — the
            // whole file is never loaded into RAM.
            await using var fileStream = new FileStream(
                pending.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);

            // R7-02: REAL byte-level progress. IProgress<long>.Report
            // posts to the UI thread's sync context (captured here on
            // the UI thread), so no manual Dispatcher call is needed.
            // Throttled to ~10 updates/second so a 100 MB upload on a
            // fast link does not flood the binding system.
            long lastReported = -1;
            var progress = new Progress<long>(bytes =>
            {
                // 64 KB chunks: report at most every ~640 KB.
                if (bytes - lastReported >= 64 * 1024 * 10 ||
                    bytes >= info.Length)
                {
                    lastReported = bytes;
                    pending.ReportUploaded(bytes);
                }
            });

            bool stored = await _connection.UploadAttachmentStreamAsync(
                token.TransferToken,
                token.Host,
                token.Port ?? FileTransferLimits.DefaultTransferPort,
                fileStream,
                info.Length,
                cancellationToken: CancellationToken.None,
                progress: progress);

            if (!stored)
            {
                // The server rejected the upload AFTER the transfer —
                // NOT a success. Keep the file (and its operationId)
                // pending for retry.
                pending.MarkFailed("Máy chủ từ chối tệp.");
                return $"{pending.FileName}: máy chủ từ chối tệp.";
            }

            // The server CONFIRMED storage + persistence — only now is
            // the upload a success (bytes-sent alone never counts).
            pending.MarkCompleted();
            return null;
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException ||
            ex is SocketException ||
            ex is EndOfStreamException)
        {
            pending.MarkFailed("Lỗi kết nối khi tải lên.");
            return $"{pending.FileName}: lỗi kết nối khi tải lên.";
        }
    }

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
        "admin_limit_reached" => "Nhóm chỉ được có MỘT quản trị viên đang hoạt động.",
        "unsupported_operation" => "Thao tác này không còn được hỗ trợ. Trưởng nhóm có thể chuyển quyền thay vì thăng/hạ trực tiếp.",
        "invalid_text" => "Tin nhắn phải chứa 1 đến 4000 ký tự.",
        "invalid_request" => "Yêu cầu không hợp lệ.",
        "operation_conflict" => "Yêu cầu bị từ chối: mã thao tác đã được dùng cho một tin nhắn khác.",
        "unavailable" => "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
