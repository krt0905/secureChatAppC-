using System.Collections.Concurrent;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Infrastructure;

/// <summary>
/// TLS-over-TCP implementation of <see cref="IChatTransport"/>
/// (moved verbatim from Chat.Client.Wpf/ChatConnection.cs in M1-T5).
///
/// Security invariants preserved:
/// - TLS 1.2/1.3 only, OS certificate validation (no bypass).
/// - Optional development-only certificate pinning: when the environment
///   variable CHATAPP_TLS_PIN_SHA256 is set, the remote certificate must
///   additionally match the pinned SHA-256 fingerprint, the expected host,
///   the validity period and the Server Authentication EKU. Any mismatch
///   rejects the connection. When the variable is absent, validation is
///   exactly the OS default — production behavior is unchanged.
/// - Single receive loop; writes serialized by a semaphore.
/// </summary>
public sealed class TlsChatConnection : IChatTransport
{
    private readonly TcpClient _client = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly string? _pinnedFingerprint;
    private DevCertificatePinning? _pinning;

    private readonly ConcurrentDictionary<
        string,
        TaskCompletionSource<AuthResponse>> _pendingAuth = new();

    // M3-T3: generic request/response correlation for non-auth types
    // (users.get_profile / users.update_profile → users.profile_result).
    private readonly ConcurrentDictionary<
        string,
        TaskCompletionSource<ChatMessage>> _pendingProfile = new();

    private SslStream? _tlsStream;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private bool _disposed;

    // M3-T4.1: host of the authenticated chat connection. When the
    // server does not advertise a file-transfer host, the transfer
    // connection reuses this host instead of a hardcoded loopback.
    private string? _connectedHost;

    public event Action<ChatMessage>? MessageReceived;
    public event Action? Disconnected;

    public bool IsConnected =>
        _tlsStream is not null && _client.Connected;

    public TlsChatConnection()
        : this(DevCertificatePinning.ReadPinnedFingerprintFromEnvironment())
    {
    }

    /// <summary>
    /// Creates a connection with an explicit pinned fingerprint (mainly
    /// for tests). Pass null to use plain OS validation. The expected host
    /// is taken from the actual ConnectAsync target, so the pin applies to
    /// whichever host the client really connects to.
    /// </summary>
    public TlsChatConnection(string? pinnedFingerprint)
    {
        _pinnedFingerprint = pinnedFingerprint;
    }

    public async Task ConnectAsync(
        string host,
        int port = 5000,
        CancellationToken cancellationToken = default)
    {
        await ConnectCoreAsync(host, port, cancellationToken, tlsHost: null);
    }

    /// <summary>
    /// Opens the connection with an explicit TLS host override
    /// (hosts-file style LAN deployments where the TCP dial targets an
    /// IP but the certificate SAN covers a DNS name).
    /// </summary>
    public async Task ConnectCoreAsync(
        string host,
        int port,
        CancellationToken cancellationToken,
        string? tlsHost)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _client.ConnectAsync(host, port, cancellationToken);

        // LAN deployment: tlsHost lets the TLS TargetHost (and the
        // certificate hostname check) use a DNS name while the TCP
        // dial targets an IP (hosts-file style deployments). When
        // omitted, both use the dialed host — behavior unchanged.
        string tlsTargetHost = tlsHost ?? host;

        // M3-T4.1: remember the chat host for transfer-endpoint
        // fallback (see ResolveTransferHostAsync).
        _connectedHost = host;

        // The pin is bound to the actual connection target so that the
        // hostname check reflects the host the client really dialed.
        if (_pinning is null &&
            !string.IsNullOrWhiteSpace(_pinnedFingerprint))
        {
            _pinning = new DevCertificatePinning(
                expectedHost: tlsTargetHost,
                expectedFingerprint: _pinnedFingerprint);
        }

        var tls = new SslStream(
            _client.GetStream(),
            leaveInnerStreamOpen: false);

        try
        {
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = tlsTargetHost,
                    EnabledSslProtocols =
                        SslProtocols.Tls12 | SslProtocols.Tls13,
                    RemoteCertificateValidationCallback =
                        _pinning is null
                            ? null
                            : (sender, cert, chain, errors) =>
                                _pinning.Validate(cert, tlsTargetHost, errors)
                                    == CertificatePinResult.Accepted
                },
                cancellationToken);

            _tlsStream = tls;
            _receiveCts =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);

            // Chỉ task này đọc dữ liệu từ server.
            _receiveTask = ReceiveLoopAsync(_receiveCts.Token);
        }
        catch
        {
            tls.Dispose();
            _client.Dispose();
            throw;
        }
    }

    public Task<AuthResponse> AuthenticateAsync(
        string requestType,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        return SendAuthRequestAsync(
            requestType, username, password, cancellationToken);
    }

    /// <summary>
    /// Sends auth.logout and awaits the correlated auth.result.
    /// Uses the same pending-waiter map as login/register: the waiter
    /// is registered under a locally generated requestId and the
    /// outgoing envelope carries the SAME id, because the server echoes
    /// the envelope's RequestId in auth.result.
    /// </summary>
    public Task<AuthResponse> LogoutAsync(
        CancellationToken cancellationToken = default)
    {
        return SendAuthRequestAsync(
            MessageTypes.AuthLogout, username: "", password: "",
            cancellationToken);
    }

    /// <summary>
    /// Sends a users.get_profile request and awaits the correlated
    /// users.profile_result (15 s timeout). M3-T3.
    /// </summary>
    public async Task<Contracts.UsersProfileResult> GetProfileAsync(
        string? username,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.UsersGetProfile,
            new Contracts.UsersGetProfile(username),
            cancellationToken);

        return response.GetPayload<Contracts.UsersProfileResult>();
    }

    /// <summary>
    /// Sends users.update_profile and awaits the correlated
    /// users.profile_result (15 s timeout). M3-T3.
    /// </summary>
    public async Task<Contracts.UsersProfileResult> UpdateDisplayNameAsync(
        string displayName,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.UsersUpdateProfile,
            new Contracts.UsersUpdateProfile(displayName),
            cancellationToken);

        return response.GetPayload<Contracts.UsersProfileResult>();
    }

    /// <summary>
    /// Sends users.update_profile with the biology section and awaits
    /// the correlated users.profile_result (15 s timeout). Biology
    /// task. The display name is always carried along because the
    /// server requires it; the biology fields are optional and null
    /// means "unchanged" server-side.
    /// </summary>
    public async Task<Contracts.UsersProfileResult> UpdateBiologyAsync(
        string displayName,
        string? birthDate,
        string? gender,
        string? address,
        string? phoneNumber,
        bool shareBioWithFriends,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.UsersUpdateProfile,
            new Contracts.UsersUpdateProfile(
                displayName,
                birthDate,
                gender,
                address,
                phoneNumber,
                shareBioWithFriends),
            cancellationToken);

        return response.GetPayload<Contracts.UsersProfileResult>();
    }

    /// <summary>
    /// Sends users.search and awaits the correlated
    /// users.search_result (15 s timeout). M4-T1.
    /// </summary>
    public async Task<Contracts.UsersSearchResult> SearchUsersAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.UsersSearch,
            new Contracts.UsersSearch(query),
            cancellationToken);

        return response.GetPayload<Contracts.UsersSearchResult>();
    }

    /// <summary>
    /// Sends friends.request and awaits the correlated
    /// friends.result (15 s timeout). M4-T2.
    /// </summary>
    public async Task<Contracts.FriendsResult> SendFriendRequestAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.FriendsRequest,
            new Contracts.FriendsSendRequest(username),
            cancellationToken);

        return response.GetPayload<Contracts.FriendsResult>()
            ?? new Contracts.FriendsResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends friends.list_incoming and awaits the correlated
    /// friends.result (15 s timeout). M4-T2.
    /// </summary>
    public async Task<Contracts.FriendsResult> ListIncomingFriendRequestsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.FriendsListIncoming,
            new Contracts.FriendsListIncomingRequest(),
            cancellationToken);

        return response.GetPayload<Contracts.FriendsResult>()
            ?? new Contracts.FriendsResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Round 6 issue 2: sends friends.list_outgoing and awaits the
    /// correlated friends.result (15 s timeout).
    /// </summary>
    public async Task<Contracts.FriendsResult> ListOutgoingFriendRequestsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.FriendsListOutgoing,
            new Contracts.FriendsListOutgoingRequest(),
            cancellationToken);

        return response.GetPayload<Contracts.FriendsResult>()
            ?? new Contracts.FriendsResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends friends.respond and awaits the correlated
    /// friends.result (15 s timeout). M4-T2.
    /// </summary>
    public async Task<Contracts.FriendsResult> RespondToFriendRequestAsync(
        long requestId,
        string action,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.FriendsRespond,
            new Contracts.FriendsRespondRequest(requestId, action),
            cancellationToken);

        return response.GetPayload<Contracts.FriendsResult>()
            ?? new Contracts.FriendsResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends friends.list and awaits the correlated
    /// friends.list_result (15 s timeout). M4-T3.
    /// </summary>
    public async Task<Contracts.FriendsListResult> ListFriendsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.FriendsList,
            new Contracts.FriendsListRequest(),
            cancellationToken);

        return response.GetPayload<Contracts.FriendsListResult>()
            ?? new Contracts.FriendsListResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends friends.remove and awaits the correlated friends.result
    /// (15 s timeout). M4-T3.
    /// </summary>
    public async Task<Contracts.FriendsResult> RemoveFriendAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.FriendsRemove,
            new Contracts.FriendsRemoveRequest(username),
            cancellationToken);

        return response.GetPayload<Contracts.FriendsResult>()
            ?? new Contracts.FriendsResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends blocks.add and awaits the correlated blocks.result
    /// (15 s timeout). M4-T4.
    /// </summary>
    public async Task<Contracts.BlocksResult> BlockUserAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.BlocksAdd,
            new Contracts.BlocksAddRequest(username),
            cancellationToken);

        return response.GetPayload<Contracts.BlocksResult>()
            ?? new Contracts.BlocksResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends blocks.remove and awaits the correlated blocks.result
    /// (15 s timeout). M4-T4.
    /// </summary>
    public async Task<Contracts.BlocksResult> UnblockUserAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.BlocksRemove,
            new Contracts.BlocksRemoveRequest(username),
            cancellationToken);

        return response.GetPayload<Contracts.BlocksResult>()
            ?? new Contracts.BlocksResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends blocks.list and awaits the correlated blocks.result
    /// (15 s timeout). M4-T4.
    /// </summary>
    public async Task<Contracts.BlocksResult> ListBlockedUsersAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.BlocksList,
            new Contracts.BlocksListRequest(),
            cancellationToken);

        return response.GetPayload<Contracts.BlocksResult>()
            ?? new Contracts.BlocksResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends private.send and awaits the correlated private.result
    /// (15 s timeout). M4-T5. Exactly one address form is required:
    /// an existing conversation id OR a recipient username.
    /// </summary>
    public async Task<Contracts.PrivateSendResult> SendPrivateMessageAsync(
        long? conversationId,
        string? recipientUsername,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.PrivateSend,
            new Contracts.PrivateSendRequest(
                conversationId, recipientUsername, operationId, text),
            cancellationToken);

        return response.GetPayload<Contracts.PrivateSendResult>()
            ?? new Contracts.PrivateSendResult(
                false, "unavailable", "Empty response from server.",
                0, 0, operationId, DateTimeOffset.MinValue);
    }

    /// <summary>
    /// Sends private.history_get and awaits the correlated
    /// private.history_result (15 s timeout). M4-T5.
    /// </summary>
    public async Task<Contracts.PrivateHistoryResult> GetPrivateHistoryAsync(
        long conversationId,
        long? beforeMessageId,
        int? limit,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.PrivateHistoryGet,
            new Contracts.PrivateHistoryRequest(
                conversationId, beforeMessageId, limit),
            cancellationToken);

        return response.GetPayload<Contracts.PrivateHistoryResult>()
            ?? new Contracts.PrivateHistoryResult(
                false, "unavailable", "Empty response from server.", [], false);
    }

    /// <summary>
    /// Sends conversations.list and awaits the correlated
    /// conversations.list_result (15 s timeout). M4-T6.
    /// </summary>
    public async Task<Contracts.ConversationsListResult> ListConversationsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.ConversationsList,
            new Contracts.ConversationsListRequest(),
            cancellationToken);

        return response.GetPayload<Contracts.ConversationsListResult>()
            ?? new Contracts.ConversationsListResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends conversations.hide and awaits the correlated
    /// conversations.hide_result (15 s timeout). Round 3 UI.
    /// </summary>
    public async Task<Contracts.ConversationsHideResult> HideConversationAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.ConversationsHide,
            new Contracts.ConversationsHideRequest(conversationId),
            cancellationToken);

        return response.GetPayload<Contracts.ConversationsHideResult>()
            ?? new Contracts.ConversationsHideResult(
                false, "unavailable", "Empty response from server.");
    }

    /// <summary>
    /// Sends groups.create and awaits the correlated
    /// groups.create_result (15 s timeout). M5-T1.
    /// </summary>
    public async Task<Contracts.GroupsCreateResult> CreateGroupAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsCreate,
            new Contracts.GroupsCreateRequest(name),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsCreateResult>()
            ?? new Contracts.GroupsCreateResult(
                false, "unavailable", "Empty response from server.", 0, "", 0);
    }

    /// <summary>
    /// Round 5: sends groups.create with the selected member
    /// usernames (additive optional Members field — backward
    /// compatible with the M5-T1 server).
    /// </summary>
    public async Task<Contracts.GroupsCreateResult> CreateGroupWithMembersAsync(
        string name,
        IReadOnlyList<string> memberUsernames,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsCreate,
            new Contracts.GroupsCreateRequest(name, memberUsernames),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsCreateResult>()
            ?? new Contracts.GroupsCreateResult(
                false, "unavailable", "Empty response from server.", 0, "", 0);
    }

    /// <summary>
    /// Sends groups.list and awaits the correlated
    /// groups.list_result (15 s timeout). Round 3 UI.
    /// </summary>
    public async Task<Contracts.GroupsListResult> ListGroupsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsList,
            new Contracts.GroupsListRequest(),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsListResult>()
            ?? new Contracts.GroupsListResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends groups.add_member and awaits the correlated
    /// groups.add_member_result (15 s timeout). Round 4 UI: DIRECT
    /// member addition (no invitation/approval).
    /// </summary>
    public async Task<Contracts.GroupsAddMemberResult> AddGroupMemberAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsAddMember,
            new Contracts.GroupsAddMemberRequest(conversationId, targetUsername),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsAddMemberResult>()
            ?? new Contracts.GroupsAddMemberResult(
                false, "unavailable", "Empty response from server.", 0, "");
    }

    /// <summary>
    /// Sends groups.members and awaits the correlated
    /// groups.members_result (15 s timeout). Round 4 UI.
    /// </summary>
    public async Task<Contracts.GroupsMembersResult> ListGroupMembersAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsMembers,
            new Contracts.GroupsMembersRequest(conversationId),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsMembersResult>()
            ?? new Contracts.GroupsMembersResult(
                false, "unavailable", "Empty response from server.", "", []);
    }

    /// <summary>
    /// Sends groups.invite and awaits the correlated
    /// groups.invitation_result (15 s timeout). M5-T2.
    /// </summary>
    public async Task<Contracts.GroupsInvitationResult> InviteToGroupAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsInvite,
            new Contracts.GroupInviteRequest(conversationId, targetUsername),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsInvitationResult>()
            ?? new Contracts.GroupsInvitationResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends groups.list_invitations and awaits the correlated
    /// groups.invitation_result (15 s timeout). M5-T2.
    /// </summary>
    public async Task<Contracts.GroupsInvitationResult> ListGroupInvitationsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsListInvitations,
            new Contracts.GroupListInvitationsRequest(),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsInvitationResult>()
            ?? new Contracts.GroupsInvitationResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends groups.respond_invitation and awaits the correlated
    /// groups.invitation_result (15 s timeout). M5-T2.
    /// </summary>
    public async Task<Contracts.GroupsInvitationResult> RespondToGroupInvitationAsync(
        long invitationId,
        bool accept,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsRespondInvitation,
            new Contracts.GroupRespondInvitationRequest(invitationId, accept),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsInvitationResult>()
            ?? new Contracts.GroupsInvitationResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends groups.list_approvals and awaits the correlated
    /// groups.approval_result (15 s timeout). M5-T3.
    /// </summary>
    public async Task<Contracts.GroupsApprovalResult> ListGroupApprovalsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsListApprovals,
            new Contracts.GroupListApprovalsRequest(),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsApprovalResult>()
            ?? new Contracts.GroupsApprovalResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends groups.review_invitation and awaits the correlated
    /// groups.approval_result (15 s timeout). M5-T3.
    /// </summary>
    public async Task<Contracts.GroupsApprovalResult> ReviewGroupInvitationAsync(
        long invitationId,
        bool approve,
        bool shareAllHistory,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsReviewInvitation,
            new Contracts.GroupReviewInvitationRequest(
                invitationId, approve, shareAllHistory),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsApprovalResult>()
            ?? new Contracts.GroupsApprovalResult(
                false, "unavailable", "Empty response from server.", []);
    }

    /// <summary>
    /// Sends groups.send and awaits the correlated groups.send_result
    /// (15 s timeout). M5-T4. operationId is the client idempotency
    /// token: a retry with the same token returns the original
    /// message instead of duplicating it.
    /// </summary>
    public async Task<Contracts.GroupSendResult> SendGroupMessageAsync(
        long conversationId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsSend,
            new Contracts.GroupSendRequest(
                conversationId, operationId, text),
            cancellationToken);

        return response.GetPayload<Contracts.GroupSendResult>()
            ?? new Contracts.GroupSendResult(
                false, "unavailable", "Empty response from server.",
                0, 0, operationId, DateTimeOffset.MinValue);
    }

    /// <summary>
    /// Sends groups.history_get and awaits the correlated
    /// groups.history_result (15 s timeout). M5-T5. Keyset pagination:
    /// beforeMessageId=null returns the newest page; limit is clamped
    /// server-side to 1..50.
    /// </summary>
    public async Task<Contracts.GroupHistoryResult> GetGroupHistoryAsync(
        long conversationId,
        long? beforeMessageId,
        int? limit,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsHistoryGet,
            new Contracts.GroupHistoryRequest(
                conversationId, beforeMessageId, limit),
            cancellationToken);

        return response.GetPayload<Contracts.GroupHistoryResult>()
            ?? new Contracts.GroupHistoryResult(
                false, "unavailable", "Empty response from server.", [], false);
    }

    /// <summary>
    /// Sends groups.leave and awaits the correlated
    /// groups.management_result (15 s timeout). M5-T6.
    /// </summary>
    public async Task<Contracts.GroupManagementResult> LeaveGroupAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsLeave,
            new Contracts.GroupLeaveRequest(conversationId),
            cancellationToken);

        return response.GetPayload<Contracts.GroupManagementResult>()
            ?? new Contracts.GroupManagementResult(
                false, "unavailable", "Empty response from server.");
    }

    /// <summary>
    /// Sends groups.remove_member and awaits the correlated
    /// groups.management_result (15 s timeout). M5-T6.
    /// </summary>
    public async Task<Contracts.GroupManagementResult> RemoveGroupMemberAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsRemoveMember,
            new Contracts.GroupRemoveMemberRequest(conversationId, targetUsername),
            cancellationToken);

        return response.GetPayload<Contracts.GroupManagementResult>()
            ?? new Contracts.GroupManagementResult(
                false, "unavailable", "Empty response from server.");
    }

    /// <summary>
    /// Sends groups.set_role and awaits the correlated
    /// groups.management_result (15 s timeout). M5-T6.
    /// </summary>
    public async Task<Contracts.GroupManagementResult> SetGroupMemberRoleAsync(
        long conversationId,
        string targetUsername,
        string newRole,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsSetRole,
            new Contracts.GroupSetRoleRequest(conversationId, targetUsername, newRole),
            cancellationToken);

        return response.GetPayload<Contracts.GroupManagementResult>()
            ?? new Contracts.GroupManagementResult(
                false, "unavailable", "Empty response from server.");
    }

    /// <summary>
    /// Sends groups.delete and awaits the correlated
    /// groups.management_result (15 s timeout). M5-T6.
    /// </summary>
    public async Task<Contracts.GroupManagementResult> DeleteGroupAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsDelete,
            new Contracts.GroupDeleteRequest(conversationId),
            cancellationToken);

        return response.GetPayload<Contracts.GroupManagementResult>()
            ?? new Contracts.GroupManagementResult(
                false, "unavailable", "Empty response from server.");
    }

    /// <summary>
    /// Sends groups.transfer_admin and awaits the correlated
    /// groups.management_result (15 s timeout). Single-ADMIN
    /// ownership model: the current ACTIVE ADMIN transfers ownership
    /// to an ACTIVE MEMBER (atomic swap). When
    /// <paramref name="leaveAfterTransfer"/> is true the old ADMIN
    /// also leaves in the same server-side transaction.
    /// NOTE: the response type is groups.management_result, which is
    /// ALREADY in the ReceiveLoopAsync pending-response whitelist —
    /// no new entry is needed (and none must be added for the
    /// unsolicited groups.event pushes).
    /// </summary>
    public async Task<Contracts.GroupManagementResult> TransferGroupAdminAsync(
        long conversationId,
        string targetUsername,
        bool leaveAfterTransfer = false,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsTransferAdmin,
            new Contracts.GroupsTransferAdminRequest(
                conversationId, targetUsername, leaveAfterTransfer),
            cancellationToken);

        return response.GetPayload<Contracts.GroupManagementResult>()
            ?? new Contracts.GroupManagementResult(
                false, "unavailable", "Empty response from server.");
    }

    /// <summary>
    /// Sends groups.ban and awaits the correlated groups.ban_result
    /// (15 s timeout). Approved ban decision: only an ACTIVE ADMIN may
    /// ban; the ban INSERT and the target's membership end are atomic
    /// server-side. The optional reason is trimmed server-side (max
    /// 500 chars).
    /// </summary>
    public async Task<Contracts.GroupManagementResult> BanGroupMemberAsync(
        long conversationId,
        string targetUsername,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsBan,
            new Contracts.GroupsBanRequest(conversationId, targetUsername, reason),
            cancellationToken);

        return response.GetPayload<Contracts.GroupManagementResult>()
            ?? new Contracts.GroupManagementResult(
                false, "unavailable", "Empty response from server.");
    }

    /// <summary>
    /// Sends groups.unban and awaits the correlated groups.ban_result
    /// (15 s timeout). Only an ACTIVE ADMIN may unban; the target is
    /// NOT re-added as a member afterwards.
    /// </summary>
    public async Task<Contracts.GroupManagementResult> UnbanGroupMemberAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsUnban,
            new Contracts.GroupsUnbanRequest(conversationId, targetUsername),
            cancellationToken);

        return response.GetPayload<Contracts.GroupManagementResult>()
            ?? new Contracts.GroupManagementResult(
                false, "unavailable", "Empty response from server.");
    }

    /// <summary>
    /// Sends groups.list_bans and awaits the correlated
    /// groups.list_bans_result (15 s timeout). Only an ACTIVE member
    /// of the group may list its ACTIVE bans.
    /// </summary>
    public async Task<Contracts.GroupsListBansResult> ListGroupBansAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.GroupsListBans,
            new Contracts.GroupsListBansRequest(conversationId),
            cancellationToken);

        return response.GetPayload<Contracts.GroupsListBansResult>()
            ?? new Contracts.GroupsListBansResult(
                false, "unavailable", "Empty response from server.",
                "", []);
    }

    /// <summary>
    /// Requests a single-use avatar upload token (M3-T4). The token
    /// response is correlated by RequestId like the profile flow.
    /// </summary>
    public Task<Contracts.UsersAvatarTokenResult>
        RequestAvatarUploadTokenAsync(
            CancellationToken cancellationToken = default)
    {
        return SendAvatarTokenRequestAsync(
            MessageTypes.UsersAvatarUploadToken,
            new Contracts.UsersAvatarUploadToken(),
            cancellationToken);
    }

    /// <summary>
    /// Requests a single-use avatar download token (M3-T4).
    /// </summary>
    public Task<Contracts.UsersAvatarTokenResult>
        RequestAvatarDownloadTokenAsync(
            string? username,
            CancellationToken cancellationToken = default)
    {
        return SendAvatarTokenRequestAsync(
            MessageTypes.UsersAvatarDownloadToken,
            new Contracts.UsersAvatarDownloadToken(username),
            cancellationToken);
    }

    private async Task<Contracts.UsersAvatarTokenResult>
        SendAvatarTokenRequestAsync(
            string type,
            object payload,
            CancellationToken cancellationToken)
    {
        ChatMessage response = await SendProfileRequestAsync(
            type, payload, cancellationToken);

        return response.GetPayload<Contracts.UsersAvatarTokenResult>();
    }

    /// <summary>
    /// Requests a single-use, claim-bound attachment upload token for
    /// one conversation (M6-T2d-1). The token response is correlated
    /// by RequestId like the profile flow.
    /// </summary>
    public async Task<Contracts.FileTokenResult>
        RequestAttachmentUploadTokenAsync(
            long conversationId,
            string originalFileName,
            long declaredSizeBytes,
            Guid operationId,
            CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                conversationId, originalFileName, declaredSizeBytes,
                operationId),
            cancellationToken);

        return response.GetPayload<Contracts.FileTokenResult>()
            ?? new Contracts.FileTokenResult(
                false, "unavailable", "Empty response from server.",
                null, null, null, null, null, null, Guid.Empty);
    }

    /// <summary>
    /// Requests a single-use, claim-bound attachment download token
    /// for one attachment message (M6-T2d-1).
    /// </summary>
    public async Task<Contracts.FileTokenResult>
        RequestAttachmentDownloadTokenAsync(
            long messageId,
            CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(messageId),
            cancellationToken);

        return response.GetPayload<Contracts.FileTokenResult>()
            ?? new Contracts.FileTokenResult(
                false, "unavailable", "Empty response from server.",
                null, null, null, null, null, null, Guid.Empty);
    }

    /// <summary>
    /// Uploads avatar bytes on a SEPARATE TLS connection (M3-T4).
    /// Binary image data never travels through the JSON chat channel.
    /// The transfer connection uses the same certificate pinning
    /// policy as the main connection.
    ///
    /// M3-T4.1: when the server does not advertise a transfer host
    /// (null/empty), the host of the authenticated chat connection is
    /// used — no hardcoded loopback fallback.
    /// </summary>
    public async Task<bool> UploadAvatarAsync(
        string transferToken,
        string? host,
        int port,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        string resolvedHost = ResolveTransferHost(host);

        await using var transfer = new FileTransferClient(_pinnedFingerprint);
        await transfer.ConnectAsync(resolvedHost, port, cancellationToken);
        return await transfer.UploadAsync(
            transferToken, content, cancellationToken);
    }

    /// <summary>
    /// Downloads avatar bytes on a SEPARATE TLS connection (M3-T4).
    /// Returns null when the server has no avatar for the user.
    /// M3-T4.1: same host-resolution rule as upload.
    /// </summary>
    public async Task<(byte[] Content, string ContentType)?>
        DownloadAvatarAsync(
            string transferToken,
            string? host,
            int port,
            CancellationToken cancellationToken = default)
    {
        string resolvedHost = ResolveTransferHost(host);

        await using var transfer = new FileTransferClient(_pinnedFingerprint);
        await transfer.ConnectAsync(resolvedHost, port, cancellationToken);
        return await transfer.DownloadAsync(
            transferToken, cancellationToken);
    }

    /// <summary>
    /// Uploads attachment bytes from a stream on a SEPARATE TLS
    /// connection (M6-T2e). The stream is consumed in chunks — the
    /// whole file is never buffered in memory. Same host-resolution
    /// and certificate-pinning rules as the avatar transfer.
    /// </summary>
    public async Task<bool> UploadAttachmentStreamAsync(
        string transferToken,
        string? host,
        int port,
        Stream source,
        long length,
        CancellationToken cancellationToken = default,
        IProgress<long>? progress = null)
    {
        string resolvedHost = ResolveTransferHost(host);

        await using var transfer = new FileTransferClient(_pinnedFingerprint);
        await transfer.ConnectAsync(resolvedHost, port, cancellationToken);
        return await transfer.UploadStreamAsync(
            transferToken, source, length, cancellationToken, progress);
    }

    /// <summary>
    /// Downloads attachment bytes into a stream on a SEPARATE TLS
    /// connection (M6-T2e). Returns null when the server rejected the
    /// transfer; the caller must discard partially written bytes.
    /// M3-T4.1: same host-resolution rule as upload.
    /// </summary>
    public async Task<(string ContentType, long BytesWritten)?>
        DownloadAttachmentStreamAsync(
            string transferToken,
            string? host,
            int port,
            Stream target,
            CancellationToken cancellationToken = default)
    {
        string resolvedHost = ResolveTransferHost(host);

        await using var transfer = new FileTransferClient(_pinnedFingerprint);
        await transfer.ConnectAsync(resolvedHost, port, cancellationToken);
        return await transfer.DownloadStreamAsync(
            transferToken, target, cancellationToken);
    }

    /// <summary>
    /// Advances the caller's read cursor for one conversation
    /// (M6-T3, NOTI-04). The token response is correlated by
    /// RequestId like the profile flow.
    /// </summary>
    public async Task<Contracts.UnreadCountResult> MarkConversationReadAsync(
        long conversationId,
        long messageId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.PrivateMarkRead,
            new Contracts.MarkReadRequest(conversationId, messageId),
            cancellationToken);

        return response.GetPayload<Contracts.UnreadCountResult>()
            ?? new Contracts.UnreadCountResult(
                false, "unavailable", "Empty response from server.", null);
    }

    /// <summary>
    /// Requests the caller's unread count for one conversation
    /// (M6-T3, NOTI-04).
    /// </summary>
    public async Task<Contracts.UnreadCountResult> GetUnreadCountAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.PrivateUnreadCountGet,
            new Contracts.UnreadCountRequest(conversationId),
            cancellationToken);

        return response.GetPayload<Contracts.UnreadCountResult>()
            ?? new Contracts.UnreadCountResult(
                false, "unavailable", "Empty response from server.", null);
    }

    /// <summary>
    /// Sets, replaces or removes the caller's ONE reaction on a
    /// message (M7-01). The token response is correlated by
    /// RequestId like the profile flow. EXPLICIT desired-state
    /// semantics: emoji non-empty = set/replace, null/empty = remove.
    /// </summary>
    public async Task<Contracts.ReactionResult> SetReactionAsync(
        long conversationId,
        long messageId,
        string? emoji,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(conversationId, messageId, emoji),
            cancellationToken);

        return response.GetPayload<Contracts.ReactionResult>()
            ?? new Contracts.ReactionResult(
                false, "unavailable", "Empty response from server.",
                messageId, conversationId, null, null);
    }

    /// <summary>
    /// Deletes a BATCH of messages in one conversation (M7-02).
    /// mode "for_me" hides them for the caller only; "for_everyone"
    /// recalls them (only the sender's own messages are accepted by
    /// the server). The response is correlated by RequestId like the
    /// profile flow.
    /// </summary>
    public async Task<Contracts.MessagesDeleteResult> DeleteMessagesAsync(
        long conversationId,
        IReadOnlyList<long> messageIds,
        string mode,
        CancellationToken cancellationToken = default)
    {
        ChatMessage response = await SendProfileRequestAsync(
            MessageTypes.MessagesDelete,
            new Contracts.MessagesDeleteRequest(conversationId, messageIds, mode),
            cancellationToken);

        return response.GetPayload<Contracts.MessagesDeleteResult>()
            ?? new Contracts.MessagesDeleteResult(
                false, "unavailable", "Empty response from server.",
                conversationId, mode, []);
    }

    /// <summary>
    /// M3-T4.1: the advertised host wins when present; otherwise the
    /// host of the authenticated chat connection is reused. Throws
    /// when neither is available (never falls back to a hardcoded
    /// address).
    /// </summary>
    private string ResolveTransferHost(string? advertisedHost)
    {
        if (!string.IsNullOrWhiteSpace(advertisedHost))
            return advertisedHost.Trim();

        if (!string.IsNullOrWhiteSpace(_connectedHost))
            return _connectedHost!;

        throw new InvalidOperationException(
            "No file-transfer host available: the server did not " +
            "advertise one and the chat connection has no host.");
    }

    private async Task<ChatMessage> SendProfileRequestAsync(
        string type,
        object payload,
        CancellationToken cancellationToken)
    {
        string requestId = Guid.NewGuid().ToString("N");

        var waiter = new TaskCompletionSource<ChatMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_pendingProfile.TryAdd(requestId, waiter))
            throw new InvalidOperationException(
                "Could not track profile request.");

        try
        {
            ChatMessage request = ChatMessageExtensions.Create(
                type, requestId, payload);

            await SendAsync(request, cancellationToken);

            return await waiter.Task.WaitAsync(
                TimeSpan.FromSeconds(15),
                cancellationToken);
        }
        finally
        {
            _pendingProfile.TryRemove(requestId, out _);
        }
    }

    private async Task<AuthResponse> SendAuthRequestAsync(
        string type,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        string requestId = Guid.NewGuid().ToString("N");

        var waiter = new TaskCompletionSource<AuthResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_pendingAuth.TryAdd(requestId, waiter))
            throw new InvalidOperationException(
                "Could not track authentication request.");

        try
        {
            ChatMessage request = ChatPayload.Create(
                type,
                new { username, password });

            // The server echoes the envelope's RequestId in auth.result,
            // so the outgoing message must carry the same id the waiter
            // is registered under, otherwise the response can never be
            // correlated and every auth request would time out.
            request.RequestId = requestId;

            await SendAsync(request, cancellationToken);

            return await waiter.Task.WaitAsync(
                TimeSpan.FromSeconds(15),
                cancellationToken);
        }
        finally
        {
            _pendingAuth.TryRemove(requestId, out _);
        }
    }

    public async Task SendAsync(
        ChatMessage message,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        SslStream stream = _tlsStream
            ?? throw new InvalidOperationException(
                "Not connected to the server.");

        // Tránh hai tác vụ ghi đồng thời vào cùng một stream.
        await _writeLock.WaitAsync(cancellationToken);

        try
        {
            await MessageFraming.WriteAsync(
                stream, message, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            SslStream stream = _tlsStream!;

            while (!cancellationToken.IsCancellationRequested)
            {
                ChatMessage? message =
                    await MessageFraming.ReadAsync(
                        stream, cancellationToken);

                if (message is null)
                    break;

                if (message.Type == "auth.result")
                {
                    var response = new AuthResponse(
                        ChatPayload.ReadBool(message.Payload, "success"),
                        ChatPayload.ReadString(message.Payload, "code")
                            ?? "unknown",
                        ChatPayload.ReadString(message.Payload, "message")
                            ?? "No message from server.",
                        ChatPayload.ReadString(message.Payload, "username"));

                    if (_pendingAuth.TryGetValue(
                            message.RequestId, out var waiter))
                    {
                        waiter.TrySetResult(response);
                    }

                    continue;
                }

                // M3-T3: correlated profile responses.
                // M3-T4: avatar token results share the same
                // request/response correlation map.
                // M4-T1: users.search_result joins the same map.
                // M4-T2: friends.result joins the same map.
                // M4-T3: friends.list_result joins the same map.
                // M4-T4: blocks.result joins the same map.
                // M4-T5: private.result and private.history_result join
                // the same map. private.received is NOT whitelisted —
                // it is an unsolicited server-push event and must reach
                // the MessageReceived subscribers.
                // M4-T6: conversations.list_result joins the same map.
                // M5-T1: groups.create_result joins the same map.
                // M5-T2: groups.invitation_result joins the same map.
                if (message.Type == MessageTypes.UsersProfileResult ||
                    message.Type == MessageTypes.UsersAvatarTokenResult ||
                    message.Type == MessageTypes.UsersSearchResult ||
                    message.Type == MessageTypes.FriendsResult ||
                    message.Type == MessageTypes.FriendsListResult ||
                    message.Type == MessageTypes.BlocksResult ||
                    message.Type == MessageTypes.PrivateResult ||
                    message.Type == MessageTypes.PrivateHistoryResult ||
                    message.Type == MessageTypes.ConversationsListResult ||
                    message.Type == MessageTypes.GroupsCreateResult ||
                    message.Type == MessageTypes.GroupsInvitationResult ||
                    // M5-T3: groups.approval_result joins the same map.
                    message.Type == MessageTypes.GroupsApprovalResult ||
                    // M5-T4: groups.send_result joins the same map.
                    // groups.received is NOT whitelisted — it is an
                    // unsolicited server-push event and must reach the
                    // MessageReceived subscribers.
                    // M5-T5: groups.history_result joins the same map.
                    message.Type == MessageTypes.GroupsSendResult ||
                    message.Type == MessageTypes.GroupsHistoryResult ||
                    // M5-T6: groups.management_result joins the same
                    // map (single response type for groups.leave,
                    // groups.remove_member, groups.set_role and
                    // groups.delete).
                    message.Type == MessageTypes.GroupsManagementResult ||
                    // M6-T2d-1: file.token_result joins the same map
                    // (single response type for file.upload_token and
                    // file.download_token).
                    message.Type == MessageTypes.FileTokenResult ||
                    // DEL-fix: conversations.hide_result joins the same
                    // map. Without this entry the server's success
                    // response fell through to MessageReceived, the
                    // pending waiter was never resolved and every hide
                    // timed out client-side (15 s) even though the
                    // server had already committed the hide row.
                    message.Type == MessageTypes.ConversationsHideResult ||
                    // Whitelist-fix: groups.list_result,
                    // groups.members_result, groups.add_member_result
                    // and private.unread_count_result are solicited
                    // responses to groups.list, groups.members,
                    // groups.add_member, private.mark_read and
                    // private.unread_count_get. Without these entries
                    // the server's success responses fell through to
                    // MessageReceived, the pending waiter was never
                    // resolved and every call timed out client-side
                    // (15 s) even though the server had already
                    // committed the work (proven: server logged
                    // "User imc listed 9 group(s)." while the client
                    // threw TimeoutException in ListGroupsAsync).
                    // groups.received, private.received and
                    // groups.event remain NOT whitelisted — they are
                    // unsolicited server-push events and must reach
                    // the MessageReceived subscribers.
                    message.Type == MessageTypes.GroupsListResult ||
                    message.Type == MessageTypes.GroupsMembersResult ||
                    message.Type == MessageTypes.GroupsAddMemberResult ||
                    // Approved ban decision: groups.ban_result and
                    // groups.list_bans_result are solicited responses
                    // to groups.ban, groups.unban and groups.list_bans.
                    // Without these entries the server's success
                    // responses fell through to MessageReceived and
                    // every ban call timed out client-side (15 s).
                    message.Type == MessageTypes.GroupsBanResult ||
                    message.Type == MessageTypes.GroupsListBansResult ||
                    message.Type == MessageTypes.PrivateUnreadCountResult ||
                    // M7-01: messages.reaction_result is the solicited
                    // response to messages.reaction_set. Without this
                    // entry the ACK fell through to MessageReceived and
                    // every reaction call timed out client-side (15 s).
                    // messages.reaction_updated remains NOT whitelisted
                    // — it is an unsolicited server-push event and must
                    // reach the MessageReceived subscribers.
                    message.Type == MessageTypes.MessagesReactionResult ||
                    // M7-02: messages.delete_result is the solicited
                    // response to messages.delete. Without this entry
                    // the ACK fell through to MessageReceived and every
                    // deletion call timed out client-side (15 s).
                    // messages.deleted remains NOT whitelisted — it is
                    // an unsolicited server-push event (recall) and
                    // must reach the MessageReceived subscribers.
                    message.Type == MessageTypes.MessagesDeleteResult)
                {
                    if (_pendingProfile.TryGetValue(
                            message.RequestId, out var profileWaiter))
                    {
                        profileWaiter.TrySetResult(message);
                    }

                    continue;
                }

                MessageReceived?.Invoke(message);
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // Đóng kết nối theo yêu cầu.
        }
        catch (IOException)
        {
            // Kết nối bị đóng hoặc gặp lỗi đọc.
        }
        catch (SocketException)
        {
            // Lỗi socket.
        }
        catch (ObjectDisposedException)
        {
            // Stream đã bị đóng.
        }
        finally
        {
            foreach (var entry in _pendingAuth)
            {
                entry.Value.TrySetException(
                    new IOException(
                        "Server disconnected before authentication completed."));
            }

            foreach (var entry in _pendingProfile)
            {
                entry.Value.TrySetException(
                    new IOException(
                        "Server disconnected before the profile request completed."));
            }

            Disconnected?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;

        _receiveCts?.Cancel();

        if (_receiveTask is not null)
        {
            try
            {
                await _receiveTask;
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        _tlsStream?.Dispose();
        _client.Dispose();
        _receiveCts?.Dispose();
        _writeLock.Dispose();
    }
}
