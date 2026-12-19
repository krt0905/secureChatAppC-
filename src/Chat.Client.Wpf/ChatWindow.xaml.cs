
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>Row model for the BẠN BÈ section (Round 3 feature D):
/// every friend with an online/offline presence dot and an unread
/// badge; clicking opens the embedded private chat.</summary>
public sealed record FriendEntry(
    string Username,
    string DisplayName,
    bool Online,
    string UnreadCountText = "",
    Visibility UnreadBadgeVisibility = Visibility.Collapsed)
{
    /// <summary>Presence dot color: green when online, gray when
    /// offline (frozen brushes — independent of the theme).</summary>
    public Brush PresenceBrush => Online
        ? FrozenSuccessBrush()
        : FrozenMutedBrush();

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

/// <summary>Row model for the NHÓM CHAT section (Round 3 feature D):
/// every ACTIVE group membership (groups.list); clicking opens the
/// embedded group chat.</summary>
public sealed record GroupEntry(
    long ConversationId,
    string Name,
    string Role,
    string UnreadCountText = "",
    Visibility UnreadBadgeVisibility = Visibility.Collapsed)
{
    public string DisplayName => Name;
}

public partial class ChatWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly string _username;

    /// <summary>
    /// M4-T5: the logged-in username, readable by child windows
    /// (SearchWindow → PrivateChatWindow) for display purposes.
    /// </summary>
    internal string OwnedUsername => _username;

    private readonly ObservableCollection<FriendEntry> _friends = new();
    private readonly ObservableCollection<GroupEntry> _groups = new();
    private readonly HashSet<string> _onlineUsers = new(StringComparer.Ordinal);

    /// <summary>Canonical conversation id per friend username, resolved
    /// from conversations.list so clicks reuse the existing PRIVATE
    /// conversation instead of creating a new one.</summary>
    private readonly Dictionary<string, long> _privateConversationIds =
        new(StringComparer.Ordinal);

    /// <summary>R7.3-01: Display Name per other-username, resolved
    /// from conversations.list / friends.list so the chat title never
    /// falls back to the login username.</summary>
    private readonly Dictionary<string, string> _privateDisplayNames =
        new(StringComparer.Ordinal);

    /// <summary>The conversation currently rendered in the embedded
    /// view (null = empty state).</summary>
    private long? _activeConversationId;
    private string? _activeFriendUsername;
    private bool _activeIsGroup;

    /// <summary>The embedded conversation workspace (feature A).
    /// Created in the constructor because it needs the transport.</summary>
    private readonly ConversationView _conversation;

    /// <summary>Reference used by the XAML event-free layout; the
    /// control is inserted into WorkspaceHost at index 0.</summary>
    private ConversationView Conversation => _conversation;

    private bool _closing;

    public ChatWindow(IChatTransport connection, string username)
    {
        InitializeComponent();

        _connection = connection;
        _username = username;

        _conversation = new ConversationView(connection);
        _conversation.Visibility = Visibility.Collapsed;
        WorkspaceHost.Children.Insert(0, _conversation);

        UsernameLabel.Text = $"Đăng nhập: {username}";
        FriendsList.ItemsSource = _friends;
        GroupsList.ItemsSource = _groups;

        Conversation.ConversationHidden += OnConversationHidden;

        // Round 4: a member added from the View Members window
        // refreshes the sidebar (group unread/role state may change).
        Conversation.MembersChanged += (_, _) => _ = RefreshSidebarAsync();

        _connection.MessageReceived += OnMessageReceived;
        _connection.Disconnected += OnDisconnected;

        ShowEmptyState();

        // Round 3 feature D: load the sidebar (friends + groups +
        // unread badges) when the window opens.
        Loaded += async (_, _) => await RefreshSidebarAsync();
    }

    /// <summary>
    /// M3-T5: runtime theme switch. Toggles Light/Dark and persists
    /// the choice locally. Client-only state: nothing is sent to the
    /// server.
    /// </summary>
    private void ThemeToggleButton_Click(
        object sender, RoutedEventArgs e)
    {
        ThemeManager.Toggle();
        UpdateThemeToggleIcon();
    }

    /// <summary>
    /// POST-M6 Bug 3: the sidebar theme button is now icon-only, so the
    /// toggle state is shown by swapping the vector icon (moon in light
    /// mode = switch to dark; sun in dark mode = switch to light) and
    /// the tooltip instead of replacing the button content.
    /// </summary>
    private void UpdateThemeToggleIcon()
    {
        if (ThemeToggleButton.Content is System.Windows.Controls.StackPanel panel
            && panel.Children.OfType<System.Windows.Shapes.Path>().FirstOrDefault()
                is System.Windows.Shapes.Path icon)
        {
            icon.Data = ThemeManager.Current == ThemeManager.Light
                ? Geometry.Parse(
                    "M20,13 A8,8 0 1,1 11,4 A6.5,6.5 0 0,0 20,13")
                : Geometry.Parse(
                    "M12,17 A5,5 0 1,0 12,7 A5,5 0 1,0 12,17 M12,1 L12,3 M12,21 L12,23 M4.2,4.2 L5.6,5.6 M18.4,18.4 L19.8,19.8 M1,12 L3,12 M21,12 L23,12 M4.2,19.8 L5.6,18.4 M18.4,5.6 L19.8,4.2");
        }

        ThemeToggleButton.ToolTip =
            ThemeManager.Current == ThemeManager.Light
                ? "Chuyển sang chế độ tối"
                : "Chuyển sang chế độ sáng";
    }

    private void OnMessageReceived(ChatMessage message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing)
                return;

            switch (message.Type)
            {
                case "presence.list":
                    _onlineUsers.Clear();

                    if (message.Payload.TryGetProperty(
                            "users", out JsonElement users) &&
                        users.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement user in users.EnumerateArray())
                        {
                            if (user.ValueKind == JsonValueKind.String)
                            {
                                string? name = user.GetString();

                                if (!string.IsNullOrWhiteSpace(name))
                                    _onlineUsers.Add(name);
                            }
                        }
                    }

                    UpdateFriendPresence();
                    break;

                case "presence.changed":
                    {
                        string? name =
                            ReadString(message.Payload, "username");

                        bool online =
                            ReadBool(message.Payload, "online");

                        if (string.IsNullOrWhiteSpace(name))
                            break;

                        if (online)
                        {
                            _onlineUsers.Add(name);
                        }
                        else
                        {
                            _onlineUsers.Remove(name);
                        }

                        UpdateFriendPresence();
                        break;
                    }

                case "private.received":
                    {
                        // Round 3: live private pushes are merged into
                        // the embedded view when the conversation is
                        // open; otherwise they refresh the sidebar so
                        // the unread badge appears.
                        string sender =
                            ReadString(message.Payload, "senderUsername") ?? "?";
                        string senderDisplayName =
                            ReadString(message.Payload, "senderDisplayName") ?? "";
                        string text =
                            ReadString(message.Payload, "text") ?? "";
                        long? messageId =
                            ReadLong(message.Payload, "messageId");
                        long? conversationId =
                            ReadLong(message.Payload, "conversationId");
                        string messageType =
                            ReadString(message.Payload, "messageType") ?? "TEXT";

                        // M7-03: the push carries the server's persisted
                        // creation timestamp — pass it through so the
                        // rendered row (and SYSTEM event prefix) uses the
                        // event time, not the client receive time.
                        DateTimeOffset createdAtUtc =
                            ReadDateTimeOffset(message.Payload, "createdAtUtc")
                                ?? DateTimeOffset.Now;

                        if (_activeConversationId.HasValue &&
                            conversationId == _activeConversationId &&
                            !_activeIsGroup)
                        {
                            Conversation.HandleLiveMessage(
                                conversationId, messageId ?? 0,
                                sender, text, messageType, senderDisplayName,
                                createdAtUtc);
                        }
                        else
                        {
                            _ = RefreshSidebarAsync();
                        }

                        break;
                    }

                case "groups.received":
                    {
                        // Round 3: live group pushes are merged into the
                        // embedded view when the group is open;
                        // otherwise they refresh the sidebar so the
                        // unread badge appears.
                        string sender =
                            ReadString(message.Payload, "senderUsername") ?? "?";
                        string senderDisplayName =
                            ReadString(message.Payload, "senderDisplayName") ?? "";
                        string text =
                            ReadString(message.Payload, "text") ?? "";
                        long? messageId =
                            ReadLong(message.Payload, "messageId");
                        long? conversationId =
                            ReadLong(message.Payload, "conversationId");
                        string messageType =
                            ReadString(message.Payload, "messageType") ?? "TEXT";

                        // M7-03: the push carries the server's persisted
                        // creation timestamp — pass it through so the
                        // rendered row (and SYSTEM event prefix) uses the
                        // event time, not the client receive time.
                        DateTimeOffset createdAtUtc =
                            ReadDateTimeOffset(message.Payload, "createdAtUtc")
                                ?? DateTimeOffset.Now;

                        if (_activeConversationId.HasValue &&
                            conversationId == _activeConversationId &&
                            _activeIsGroup)
                        {
                            Conversation.HandleLiveMessage(
                                conversationId, messageId ?? 0,
                                sender, text, messageType, senderDisplayName,
                                createdAtUtc);
                        }
                        else
                        {
                            _ = RefreshSidebarAsync();
                        }

                        break;
                    }

                case "groups.event":
                    {
                        // M6-T3 (O3): a post-commit group-management
                        // push event. The sidebar reloads so membership
                        // changes (added/removed/left/deleted) are
                        // reflected immediately.
                        _ = RefreshSidebarAsync();

                        // ORDER FIX (system event order): the event row
                        // itself is NOT rendered here anymore. The
                        // durable groups.received push (real message id)
                        // is the authoritative render path — rendering
                        // this ephemeral push as well produced TWO rows
                        // per event (different ids defeat the message-id
                        // dedup), which scrambled the perceived
                        // chronology. If the server could not persist
                        // the SYSTEM row it logs a warning and no row is
                        // shown until the next history reload — the same
                        // degradation as any other persistence failure.

                        // GROUP CHAT UI REDESIGN: keep the header
                        // member count and the role-gated sidebar
                        // actions in sync with membership/role events
                        // (no extra server request beyond the existing
                        // groups.members call).
                        Conversation.HandleGroupMembershipChanged(
                            ReadString(message.Payload, "eventType"),
                            ReadString(message.Payload, "newRole"));
                        break;
                    }

                case "messages.reaction_updated":
                    {
                        // M7-01: a post-commit reaction push. Applied
                        // ONLY when the affected conversation is the
                        // active one and the mode matches — a stale
                        // update after a conversation switch is dropped
                        // (the guard mirrors private.received /
                        // groups.received). The payload's MyEmoji is
                        // THIS viewer's own reaction (resolved
                        // per-recipient server-side), so applying it
                        // never double-counts the actor's ACK.
                        long? messageId = ReadLong(message.Payload, "messageId");
                        long? conversationId = ReadLong(message.Payload, "conversationId");
                        bool isGroup = ReadBool(message.Payload, "isGroup");
                        string? myReaction = ReadString(message.Payload, "myEmoji");

                        List<Contracts.ReactionCountItem>? counts = null;

                        if (message.Payload.TryGetProperty(
                                "counts", out JsonElement countsEl) &&
                            countsEl.ValueKind == JsonValueKind.Array)
                        {
                            counts = new List<Contracts.ReactionCountItem>();

                            foreach (JsonElement c in countsEl.EnumerateArray())
                            {
                                string? emoji = ReadString(c, "emoji");
                                int count = ReadInt(c, "count");

                                if (!string.IsNullOrEmpty(emoji))
                                    counts.Add(new(emoji, count));
                            }
                        }

                        if (_activeConversationId.HasValue &&
                            conversationId == _activeConversationId &&
                            isGroup == _activeIsGroup)
                        {
                            Conversation.HandleReactionUpdated(
                                conversationId, messageId ?? 0,
                                counts, myReaction);
                        }

                        break;
                    }

                case "messages.deleted":
                    {
                        // M7-02: a post-commit recall push (the sender
                        // deleted for everyone). Applied ONLY when the
                        // affected conversation is the active one and
                        // the mode matches — the guard mirrors
                        // messages.reaction_updated. The row is replaced
                        // in place with the neutral recalled placeholder.
                        long? messageId = ReadLong(message.Payload, "messageId");
                        long? conversationId = ReadLong(message.Payload, "conversationId");
                        bool isGroup = ReadBool(message.Payload, "isGroup");

                        if (_activeConversationId.HasValue &&
                            conversationId.HasValue &&
                            conversationId == _activeConversationId &&
                            isGroup == _activeIsGroup)
                        {
                            Conversation.HandleMessageDeleted(
                                conversationId.Value, messageId ?? 0);
                        }

                        break;
                    }

                case "error":
                    {
                        // Server errors surface in the embedded view's
                        // status line; nothing to render here.
                        break;
                    }
            }
        });
    }

    private void OnDisconnected()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_closing)
            {
                FriendsStatusText.Text = "Đã mất kết nối với server.";
            }
        });
    }

    // ------------------------------------------------------------------
    // M3-T3: user profile (view own / view public / edit display name)
    // ------------------------------------------------------------------

    private async void ProfileButton_Click(
        object sender, RoutedEventArgs e)
    {
        await ShowProfileAsync(_username, isOwnProfile: true);
    }

    // ------------------------------------------------------------------
    // M4-T1: user search (P0 USER-04)
    // ------------------------------------------------------------------

    private void SearchUsersButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new SearchWindow(_connection)
        {
            Owner = this
        };

        window.ShowDialog();

        // Round 5 issue 1: a friend request sent from the search
        // window changes friendship state once accepted — refresh the
        // sidebar so BẠN BÈ stays current.
        _ = RefreshSidebarAsync();
    }

    // ------------------------------------------------------------------
    // M5-T1: group creation (P0 GROUP-01)
    // ------------------------------------------------------------------

    private void CreateGroupButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new GroupCreationWindow(_connection, _username)
        {
            Owner = this
        };

        window.ShowDialog();

        // Round 4 feature B root-cause fix: the dialog previously
        // closed without any sidebar refresh, so a successfully
        // created group only appeared in NHÓM CHAT after some other
        // event triggered a reload. The server has ALREADY committed
        // the group before the dialog shows success (the ACK carries
        // the conversation id), so refreshing here is safe — the UI
        // never claims success before the DB commit.
        if (window.CreatedConversationId is long createdId && createdId > 0)
        {
            // The ACK also carries the CANONICAL saved name — use it
            // for the immediate row and the workspace title (never
            // the textbox value, never a placeholder).
            _ = OpenCreatedGroupAsync(createdId, window.CreatedGroupName);
        }
        else
        {
            // The dialog closed without a creation (or after an
            // error): still refresh so any concurrent change shows.
            _ = RefreshSidebarAsync();
        }
    }

    /// <summary>Round 4 feature B: shows the group that was just
    /// created in the embedded workspace and makes it visible in
    /// NHÓM CHAT immediately.
    ///
    /// Post-M6 diagnostic fix: the create ACK carries BOTH the
    /// conversation id AND the canonical saved name, so the row is
    /// added to the bound collection on the UI thread BEFORE any
    /// refresh — the user sees the group with its real name without
    /// waiting for groups.list. The "Nhóm mới" placeholder is gone.
    ///
    /// Reconciliation: the refresh generation guard is preserved.
    /// LoadGroupsAsync rebuilds the list from the authoritative
    /// groups.list response; because the row is keyed by
    /// ConversationId, a successful refresh simply replaces the
    /// ACK-confirmed row with the identical authoritative row (no
    /// duplicate). A refresh that completes BEFORE the ACK row is
    /// added cannot remove it (the add happens after the await), and
    /// a refresh that starts later rebuilds from server state that
    /// already includes the committed group. If the authoritative
    /// list does not include the id (e.g. the caller hid/left the
    /// group from another session), the refresh wins — no permanent
    /// override masks later server updates.
    /// No Task.Delay or retry loops are used.</summary>
    /// <param name="conversationId">ACK-confirmed conversation id.</param>
    /// <param name="groupName">Canonical name from the create ACK;
    /// null when the ACK unexpectedly lacked a usable name.</param>
    private async Task OpenCreatedGroupAsync(
        long conversationId, string? groupName)
    {
        // Resolve the display name WITHOUT inventing one: prefer the
        // ACK name; if it is missing, fall back to an authoritative
        // groups.list lookup; if that also fails, show a clear sync
        // error instead of a placeholder name.
        string resolvedName = groupName ?? "";

        if (string.IsNullOrWhiteSpace(resolvedName))
        {
            int generation = ++_sidebarRefreshGeneration;
            await LoadGroupsAsync(generation);

            GroupEntry? authoritative = _groups.FirstOrDefault(
                g => g.ConversationId == conversationId);

            if (authoritative is null)
            {
                GroupsStatusText.Text =
                    "Đã tạo nhóm nhưng chưa đồng bộ được tên nhóm. " +
                    "Vui lòng tải lại danh sách nhóm.";
                return;
            }

            resolvedName = authoritative.Name;
        }

        // Make the row visible IMMEDIATELY (UI thread, bound
        // collection), keyed by ConversationId — before any refresh.
        GroupEntry? existing = _groups.FirstOrDefault(
            g => g.ConversationId == conversationId);

        if (existing is null)
        {
            _groups.Insert(0, new GroupEntry(conversationId, resolvedName, "ADMIN"));
        }
        else if (!string.Equals(existing.Name, resolvedName, StringComparison.Ordinal))
        {
            // Keep the single row in sync with the canonical name.
            int index = _groups.IndexOf(existing);
            _groups[index] = existing with { Name = resolvedName };
        }

        ShowConversation(
            conversationId,
            ConversationView.ConversationMode.Group,
            resolvedName,
            groupName: resolvedName);

        // Follow-up authoritative refresh (friends + groups). The
        // generation guard in LoadGroupsAsync prevents a stale
        // response from clobbering newer state; the rebuild is keyed
        // by ConversationId so the ACK row is replaced, not
        // duplicated.
        _ = RefreshSidebarAsync();
    }

    // ------------------------------------------------------------------
    // M4-T2: incoming friend requests (P0 FRIEND-03/04)
    // ------------------------------------------------------------------

    private void FriendRequestsButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new FriendRequestsWindow(_connection)
        {
            Owner = this
        };

        window.ShowDialog();

        // Round 5 issue 1: accepting/rejecting a request changes the
        // accepted-friend set — refresh BẠN BÈ immediately (all
        // friends, online AND offline, come from friends.list).
        _ = RefreshSidebarAsync();
    }

    // Round 4: the GroupInvitationsButton_Click and
    // GroupApprovalsButton_Click handlers were removed together with
    // their sidebar buttons — members are added DIRECTLY from the
    // View Members window (groups.add_member). The legacy server
    // endpoints (groups.invite / groups.list_invitations /
    // groups.respond_invitation / groups.list_approvals /
    // groups.review_invitation) remain registered and keep their full
    // authorization; GroupInvitationsWindow / GroupApprovalsWindow
    // stay in the project (unused, no UI entry point).

    // ------------------------------------------------------------------
    // M4-T3: friend list & remove friend (P0 FRIEND-01/05)
    // ------------------------------------------------------------------

    private void FriendListButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new FriendListWindow(_connection)
        {
            Owner = this
        };

        // Round 6 issue 6: "Nhắn tin" in the friend list opens the
        // PRIVATE conversation in THIS window's embedded workspace.
        // The event fires on the UI thread (button click), so
        // OpenPrivateChat runs directly — no dispatcher hop needed.
        window.ChatRequested += (_, username) => OpenPrivateChat(username);

        window.ShowDialog();

        // Round 5 issue 1: removing a friend must remove the row from
        // BẠN BÈ right away — refresh after the dialog closes.
        _ = RefreshSidebarAsync();
    }

    // ------------------------------------------------------------------
    // M4-T4: blocked users list & unblock (P0 BLOCK-02/03)
    // ------------------------------------------------------------------

    private void BlockedListButton_Click(
        object sender, RoutedEventArgs e)
    {
        var window = new BlockedListWindow(_connection)
        {
            Owner = this
        };

        window.ShowDialog();

        // Round 5 issue 1: unblocking restores messaging but does not
        // change the friend set; refresh anyway so presence/badges
        // stay consistent.
        _ = RefreshSidebarAsync();
    }

    // ------------------------------------------------------------------
    // Round 3 feature D: sidebar loading (BẠN BÈ + NHÓM CHAT)
    // ------------------------------------------------------------------

    /// <summary>Reloads BẠN BÈ (friends + presence + unread badges)
    /// and NHÓM CHAT (groups.list). A failure in one section leaves
    /// the other section loaded.</summary>
    /// <summary>R7-05 (G14): sidebar refresh generation counter.
    /// Incremented when a refresh STARTS; a response captured an older
    /// token is discarded instead of Clear()+rebuilding the lists.
    /// Without this, a concurrent refresh (groups.received,
    /// groups.event, private.received, MembersChanged — all
    /// fire-and-forget) could interleave with OpenCreatedGroupAsync
    /// and overwrite the just-created group with a stale response.</summary>
    private int _sidebarRefreshGeneration;

    private async Task RefreshSidebarAsync()
    {
        int generation = ++_sidebarRefreshGeneration;
        await LoadFriendsAsync(generation);
        await LoadGroupsAsync(generation);
    }

    private async Task LoadFriendsAsync(int generation)
    {
        FriendsStatusText.Text = "";

        try
        {
            Contracts.FriendsListResult result =
                await _connection.ListFriendsAsync();

            // R7-05: a response from an older refresh generation is
            // stale — applying it would overwrite newer state.
            if (generation != _sidebarRefreshGeneration)
                return;

            if (!result.Success)
            {
                FriendsStatusText.Text = "Không tải được danh sách bạn bè.";
                return;
            }

            // Resolve canonical PRIVATE conversation ids so a click
            // reuses the existing conversation (no duplicates).
            await LoadPrivateConversationIdsAsync();

            var friends = result.Friends
                .Select(f => new FriendEntry(
                    f.Username,
                    // R7.3-01: neutral fallback — the login username
                    // is never rendered as the friend's display name.
                    ResolveDisplayName(f.DisplayName),
                    _onlineUsers.Contains(f.Username)))
                .ToList();

            await AttachUnreadBadgesToFriendsAsync(friends);

            _friends.Clear();
            foreach (FriendEntry entry in friends)
                _friends.Add(entry);

            FriendsStatusText.Text = friends.Count == 0
                ? "Bạn chưa có người bạn nào."
                : "";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            FriendsStatusText.Text = "Không tải được danh sách bạn bè.";
        }
    }

    /// <summary>Fetches conversations.list once and stores the
    /// canonical PRIVATE conversation id per other-username.</summary>
    private async Task LoadPrivateConversationIdsAsync()
    {
        try
        {
            Contracts.ConversationsListResult result =
                await _connection.ListConversationsAsync();

            if (!result.Success)
                return;

            _privateConversationIds.Clear();
            _privateDisplayNames.Clear();

            foreach (Contracts.ConversationListItem c in result.Conversations)
            {
                if (!string.IsNullOrWhiteSpace(c.OtherUsername))
                {
                    _privateConversationIds[c.OtherUsername] = c.ConversationId;
                    _privateDisplayNames[c.OtherUsername] =
                        ResolveDisplayName(c.OtherDisplayName);
                }
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            // Non-fatal: clicks fall back to username-addressed sends.
        }
    }

    private async Task LoadGroupsAsync(int generation)
    {
        GroupsStatusText.Text = "";

        try
        {
            Contracts.GroupsListResult result =
                await _connection.ListGroupsAsync();

            // R7-05: stale response — discard, never Clear() the list.
            if (generation != _sidebarRefreshGeneration)
                return;

            if (!result.Success)
            {
                GroupsStatusText.Text = "Không tải được danh sách nhóm.";
                return;
            }

            var groups = result.Groups
                .Select(g => new GroupEntry(
                    g.ConversationId, g.GroupName, g.Role))
                .ToList();

            await AttachUnreadBadgesToGroupsAsync(groups);

            _groups.Clear();
            foreach (GroupEntry entry in groups)
                _groups.Add(entry);

            GroupsStatusText.Text = groups.Count == 0
                ? "Bạn chưa tham gia nhóm nào."
                : "";
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            GroupsStatusText.Text = "Không tải được danh sách nhóm.";
        }
    }

    /// <summary>NOTI-04: attaches unread badges to the friend rows
    /// (a failed count simply leaves the badge hidden).</summary>
    private async Task AttachUnreadBadgesToFriendsAsync(List<FriendEntry> friends)
    {
        for (int i = 0; i < friends.Count; i++)
        {
            if (!_privateConversationIds.TryGetValue(
                    friends[i].Username, out long conversationId))
            {
                continue;
            }

            long unread = await ReadUnreadCountAsync(conversationId);

            if (unread > 0)
            {
                friends[i] = friends[i] with
                {
                    UnreadCountText = unread > 99 ? "99+" : unread.ToString(),
                    UnreadBadgeVisibility = Visibility.Visible
                };
            }
        }
    }

    private async Task AttachUnreadBadgesToGroupsAsync(List<GroupEntry> groups)
    {
        for (int i = 0; i < groups.Count; i++)
        {
            long unread = await ReadUnreadCountAsync(groups[i].ConversationId);

            if (unread > 0)
            {
                groups[i] = groups[i] with
                {
                    UnreadCountText = unread > 99 ? "99+" : unread.ToString(),
                    UnreadBadgeVisibility = Visibility.Visible
                };
            }
        }
    }

    private async Task<long> ReadUnreadCountAsync(long conversationId)
    {
        try
        {
            Contracts.UnreadCountResult count =
                await _connection.GetUnreadCountAsync(conversationId);

            if (count.Success && count.UnreadCount is > 0)
                return count.UnreadCount.Value;
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            // Badge stays hidden for this conversation.
        }

        return 0;
    }

    // ------------------------------------------------------------------
    // Round 3 feature A: embedded workspace switching
    // ------------------------------------------------------------------

    private void ShowEmptyState()
    {
        _activeConversationId = null;
        _activeFriendUsername = null;
        _activeIsGroup = false;

        Conversation.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Visible;
    }

    private void ShowConversation(
        long? conversationId,
        ConversationView.ConversationMode mode,
        string title,
        string otherUsername = "",
        string groupName = "",
        string myRole = "")
    {
        _activeConversationId = conversationId;
        _activeIsGroup = mode == ConversationView.ConversationMode.Group;
        _activeFriendUsername = _activeIsGroup ? null : otherUsername;

        EmptyState.Visibility = Visibility.Collapsed;
        Conversation.Visibility = Visibility.Visible;
        Conversation.Configure(mode, _username, title, conversationId,
            otherUsername, groupName, myRole);
    }

    /// <summary>Feature E: after a successful caller-only hide, clear
    /// the workspace and refresh the sidebar (the conversation
    /// disappears from the lists until a new message arrives).</summary>
    private void OnConversationHidden(object? sender, EventArgs e)
    {
        ShowEmptyState();
        _ = RefreshSidebarAsync();
    }

    // ------------------------------------------------------------------
    // Round 3 feature D: sidebar click handlers
    // ------------------------------------------------------------------

    private void FriendsList_Click(object sender, MouseButtonEventArgs e)
    {
        if (FriendsList.SelectedItem is not FriendEntry entry ||
            string.IsNullOrWhiteSpace(entry.Username))
        {
            return;
        }

        // R7.3-01: the chat title shows the DISPLAY NAME (never the
        // login username); the username is still used for routing.
        OpenPrivateChat(entry.Username, entry.DisplayName);
    }

    private void GroupsList_Click(object sender, MouseButtonEventArgs e)
    {
        if (GroupsList.SelectedItem is not GroupEntry entry ||
            entry.ConversationId <= 0)
        {
            return;
        }

        // Post-M6 diagnostic fix: the workspace title shows the plain
        // saved group name — no "Nhóm:" prefix (the sidebar row and
        // the title must match).
        ShowConversation(
            entry.ConversationId,
            ConversationView.ConversationMode.Group,
            entry.Name,
            groupName: entry.Name,
            myRole: entry.Role);

        // Opening the group marks it read (badge clears on refresh).
        _ = MarkConversationReadAsync(entry.ConversationId);
    }

    /// <summary>Opens the PRIVATE conversation with the given user in
    /// the embedded workspace. The server resolves/creates the
    /// conversation and enforces all authorization (friendship /
    /// blocking) rules — the client only sends the target username.
    /// </summary>
    private void OpenPrivateChat(string username, string? displayName = null)
    {
        long? conversationId = _privateConversationIds.TryGetValue(
            username, out long id) ? id : null;

        // R7.3-01: the title uses the DISPLAY NAME with a neutral
        // fallback — the login username is never rendered. The
        // username is still passed as otherUsername for routing.
        // The display-name map (from conversations.list) wins over
        // the caller-supplied value when present.
        string resolvedName =
            _privateDisplayNames.TryGetValue(username, out string? mapped)
                && !string.IsNullOrWhiteSpace(mapped)
                    ? mapped
                    : ResolveDisplayName(displayName);
        string title = $"Trò chuyện với {resolvedName}";

        ShowConversation(
            conversationId,
            ConversationView.ConversationMode.Private,
            title,
            otherUsername: username);

        if (conversationId.HasValue)
        {
            // Opening the conversation marks it read (badge clears on
            // refresh). Fire-and-forget: a failure only means the
            // badge may reappear on next refresh.
            _ = MarkConversationReadAsync(conversationId.Value);
        }
    }

    private async Task MarkConversationReadAsync(long conversationId)
    {
        try
        {
            await _connection.MarkConversationReadAsync(
                conversationId, messageId: long.MaxValue);
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            // Non-fatal: the badge may reappear on next refresh.
        }
    }

    /// <summary>Round 3: entry point used by SearchWindow so a search
    /// result opens in the embedded workspace instead of a separate
    /// window. The conversation id is resolved lazily (the canonical
    /// PRIVATE conversation may not exist yet).</summary>
    internal void OpenPrivateChatFromSearch(
        string username, string? displayName = null)
    {
        OpenPrivateChat(username, displayName);
    }

    /// <summary>R7.3-01: presentation-only helper — returns the
    /// Display Name when present, otherwise a neutral placeholder.
    /// The login username is NEVER returned (approved product
    /// policy, consistent with R7.2-02).</summary>
    internal static string ResolveDisplayName(string? displayName)
        => string.IsNullOrWhiteSpace(displayName)
            ? "Người dùng"
            : displayName.Trim();

    /// <summary>Re-renders the BẠN BÈ rows with the current presence
    /// set (keeps unread badges intact).</summary>
    private void UpdateFriendPresence()
    {
        for (int i = 0; i < _friends.Count; i++)
        {
            _friends[i] = _friends[i] with
            {
                Online = _onlineUsers.Contains(_friends[i].Username)
            };
        }
    }

    private async Task ShowProfileAsync(
        string username, bool isOwnProfile)
    {
        var window = new ProfileWindow(_connection, username, isOwnProfile)
        {
            Owner = this
        };

        // Load before showing so failures surface as a message box
        // instead of an empty dialog.
        bool loaded = await window.LoadAsync();

        if (!loaded)
        {
            MessageBox.Show(
                this,
                "Không tải được hồ sơ. Người dùng có thể không tồn tại.",
                "Hồ sơ",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        window.ShowDialog();
    }

    private async void LogoutButton_Click(
        object sender, RoutedEventArgs e)
    {
        LogoutButton.IsEnabled = false;

        try
        {
            // Gửi auth.logout và chờ auth.result tương ứng (15s).
            AuthResponse result = await _connection.LogoutAsync();

            if (!result.Success)
            {
                FriendsStatusText.Text =
                    $"[LỖI] Đăng xuất thất bại: {result.Message}";
                LogoutButton.IsEnabled = _connection.IsConnected;
                return;
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            // Kết nối đã hỏng trong lúc đăng xuất — vẫn quay về màn
            // hình đăng nhập; trạng thái phía server sẽ tự dọn dẹp
            // khi server phát hiện kết nối đứt.
            FriendsStatusText.Text =
                "[HỆ THỐNG] Kết nối đã đóng trong lúc đăng xuất.";
        }

        await ReturnToLoginAsync();
    }

    /// <summary>
    /// Returns to the login screen. The connection is handed over to a
    /// new MainWindow (still open after logout) unless it is dead, in
    /// which case it is disposed and MainWindow will reconnect.
    /// </summary>
    private async Task ReturnToLoginAsync()
    {
        _closing = true;

        _connection.MessageReceived -= OnMessageReceived;
        _connection.Disconnected -= OnDisconnected;

        bool connectionAlive = _connection.IsConnected;

        var loginWindow = new MainWindow();

        if (connectionAlive)
        {
            // Chuyển quyền sở hữu kết nối (vẫn mở) về cửa sổ đăng nhập.
            MarkConnectionTransferred();
            loginWindow.AdoptConnection(_connection);
        }
        else
        {
            await _connection.DisposeAsync();
        }

        loginWindow.Show();

        Close();
    }

    private static string? ReadString(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static long? ReadLong(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt64(out long result)
            ? result
            : null;
    }

    private static bool ReadBool(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.True;
    }

    /// <summary>M7-01: reads an int property (reaction counts).</summary>
    private static int ReadInt(JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt32(out int result)
            ? result
            : 0;
    }

    /// <summary>M7-03: reads a timestamp property (push creation
    /// time). JSON timestamps deserialize as ISO-8601 strings.</summary>
    private static DateTimeOffset? ReadDateTimeOffset(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String &&
               value.TryGetDateTimeOffset(out DateTimeOffset result)
            ? result
            : null;
    }

    protected override async void OnClosed(EventArgs e)
    {
        _closing = true;

        _connection.MessageReceived -= OnMessageReceived;
        _connection.Disconnected -= OnDisconnected;

        // Khi đăng xuất, quyền sở hữu kết nối đã được chuyển sang
        // MainWindow (ReturnToLoginAsync) — không dispose ở đây.
        if (!_logoutTransferredConnection)
            await _connection.DisposeAsync();

        base.OnClosed(e);
    }

    private bool _logoutTransferredConnection;

    /// <summary>
    /// Marks the connection as handed over to MainWindow during logout,
    /// so OnClosed does not dispose it.
    /// </summary>
    internal void MarkConnectionTransferred()
    {
        _logoutTransferredConnection = true;
    }
}
