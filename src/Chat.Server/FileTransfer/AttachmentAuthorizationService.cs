using System.Data.Common;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Files;
using Chat.Server.Core.Friends;
using Microsoft.Extensions.Logging;

namespace Chat.Server.FileTransfer;

/// <summary>
/// EF-backed attachment authorization (M6-T2d-1). Implements the
/// PRIVATE and GROUP conversation rules from
/// <see cref="IAttachmentAuthorizationService"/> using fresh
/// server-side state on EVERY call — the same method serves token
/// issuance and the transfer-start recheck, so a membership/block/
/// soft-delete change between the two points is always observed.
///
/// Linearization note (task §14): the transfer-start recheck is the
/// authorization linearization point for the binary transfer. It runs
/// BEFORE the first payload byte is consumed (upload) or before the
/// storage stream is opened (download). A revocation that commits
/// after the recheck does not abort an in-flight transfer (E/F in the
/// task matrix) — final persistence is M6-T2d-2's responsibility and
/// must re-authorize there.
/// </summary>
public sealed class AttachmentAuthorizationService
    : IAttachmentAuthorizationService
{
    private readonly IConversationRepository _conversations;
    private readonly IGroupRepository _groups;
    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;
    private readonly ILogger<AttachmentAuthorizationService> _logger;

    public AttachmentAuthorizationService(
        IConversationRepository conversations,
        IGroupRepository groups,
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<AttachmentAuthorizationService> logger)
    {
        _conversations = conversations;
        _groups = groups;
        _friends = friends;
        _accounts = accounts;
        _logger = logger;
    }

    /// <summary>
    /// Round 7.4: per-user history deletion boundary check. When the
    /// caller deleted (hid) the conversation's history, attachments
    /// belonging to messages at or before the boundary are rejected
    /// with NotMember (one generic code — no enumeration of hidden
    /// content). Runs on FRESH state at BOTH authorization points
    /// (token issuance and transfer-start recheck), so a token issued
    /// before a deletion can never complete a download after the
    /// boundary commits. Null boundary = no restriction.
    /// </summary>
    private async Task<bool> IsHiddenByDeletionBoundaryAsync(
        long callerId,
        long conversationId,
        long messageId,
        CancellationToken cancellationToken)
    {
        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, callerId, cancellationToken);

        return boundary.HasValue && messageId <= boundary.Value;
    }

    /// <inheritdoc />
    public async Task<AttachmentAuthorizationStatus> AuthorizeUploadAsync(
        string callerUsername,
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        AccountRecord? caller = await ResolveCallerAsync(
            callerUsername, cancellationToken);

        if (caller is null)
            return AttachmentAuthorizationStatus.Unauthorized;

        try
        {
            // PRIVATE first: FindPrivateByIdAsync returns null for
            // GROUP/nonexistent/soft-deleted conversations, so the two
            // branches share one generic not-found code (no
            // enumeration of other conversations).
            PrivateConversation? privateConversation =
                await _conversations.FindPrivateByIdAsync(
                    conversationId, cancellationToken);

            if (privateConversation is not null)
            {
                if (!await _conversations.IsParticipantAsync(
                        conversationId, caller.Id, cancellationToken))
                {
                    return AttachmentAuthorizationStatus.NotMember;
                }

                // The other participant's id comes from the canonical
                // pair stored on the conversation — never client input.
                long otherId = privateConversation.UserLowId == caller.Id
                    ? privateConversation.UserHighId
                    : privateConversation.UserLowId;

                bool blocked =
                    await _friends.IsBlockedAsync(
                        caller.Id, otherId, cancellationToken) ||
                    await _friends.IsBlockedAsync(
                        otherId, caller.Id, cancellationToken);

                return blocked
                    ? AttachmentAuthorizationStatus.Blocked
                    : AttachmentAuthorizationStatus.Allowed;
            }

            // GROUP: live group + ACTIVE membership (ADMIN and MEMBER
            // are both allowed; former members fail the role lookup).
            // Ban enforcement (approved ban decision): a banned user
            // is never an ACTIVE member (the ban ends the membership
            // atomically), so the role lookup already rejects them —
            // the explicit IsBannedAsync check below is defense in
            // depth for the upload path.
            CreatedGroup? group = await _groups.FindGroupByIdAsync(
                conversationId, cancellationToken);

            if (group is null)
                return AttachmentAuthorizationStatus.ConversationNotFound;

            if (await _groups.IsBannedAsync(
                    conversationId, caller.Id, cancellationToken))
            {
                return AttachmentAuthorizationStatus.NotMember;
            }

            string? role = await _groups.GetActiveMemberRoleAsync(
                conversationId, caller.Id, cancellationToken);

            return role is null
                ? AttachmentAuthorizationStatus.NotMember
                : AttachmentAuthorizationStatus.Allowed;
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or DbException)
        {
            _logger.LogError(ex,
                "Attachment upload authorization failed for {Username} in conversation {ConversationId}.",
                callerUsername, conversationId);

            return AttachmentAuthorizationStatus.Unavailable;
        }
    }

    /// <inheritdoc />
    public async Task<(AttachmentAuthorizationStatus Status, string? StorageName)>
        AuthorizeDownloadAsync(
            string callerUsername,
            long messageId,
            CancellationToken cancellationToken = default)
    {
        AccountRecord? caller = await ResolveCallerAsync(
            callerUsername, cancellationToken);

        if (caller is null)
            return (AttachmentAuthorizationStatus.Unauthorized, null);

        try
        {
            // Resolve the attachment + its message scope server-side.
            // A missing/soft-deleted message or a message without an
            // attachment row yields the same generic not-found.
            AttachmentMessageScope? scope =
                await _conversations.FindAttachmentMessageScopeAsync(
                    messageId, cancellationToken);

            if (scope is null)
                return (AttachmentAuthorizationStatus.AttachmentNotFound, null);

            if (scope.ConversationType == ConversationTypes.Private)
            {
                if (!await _conversations.IsParticipantAsync(
                        scope.ConversationId, caller.Id, cancellationToken))
                {
                    return (AttachmentAuthorizationStatus.NotMember, null);
                }

                // Round 7.4: the caller's per-user history deletion
                // boundary — attachments on messages at or before the
                // boundary are not authorized for this caller.
                if (await IsHiddenByDeletionBoundaryAsync(
                        caller.Id, scope.ConversationId, messageId,
                        cancellationToken))
                {
                    return (AttachmentAuthorizationStatus.NotMember, null);
                }

                // M7-02: the caller hid THIS message for themselves —
                // its attachments are not downloadable by them (other
                // viewers are unaffected).
                if (await _conversations.IsMessageHiddenForUserAsync(
                        messageId, caller.Id, cancellationToken))
                {
                    return (AttachmentAuthorizationStatus.NotMember, null);
                }

                long otherId = scope.UserLowId == caller.Id
                    ? scope.UserHighId!.Value
                    : scope.UserLowId!.Value;

                bool blocked =
                    await _friends.IsBlockedAsync(
                        caller.Id, otherId, cancellationToken) ||
                    await _friends.IsBlockedAsync(
                        otherId, caller.Id, cancellationToken);

                return blocked
                    ? (AttachmentAuthorizationStatus.Blocked, null)
                    : (AttachmentAuthorizationStatus.Allowed, scope.StorageName);
            }

            // GROUP download: live group + ACTIVE membership + the
            // ACTIVE membership's history boundary against the
            // message's created_at (M5-T3-D02, enforced here against
            // fresh state — previous intervals never grant access).
            // Ban enforcement (approved ban decision): a banned user
            // is never an ACTIVE member (the ban ends the membership
            // atomically), so the role lookup already rejects them —
            // the explicit IsBannedAsync check below is defense in
            // depth for the download path.
            CreatedGroup? group = await _groups.FindGroupByIdAsync(
                scope.ConversationId, cancellationToken);

            if (group is null)
                return (AttachmentAuthorizationStatus.ConversationNotFound, null);

            if (await _groups.IsBannedAsync(
                    scope.ConversationId, caller.Id, cancellationToken))
            {
                return (AttachmentAuthorizationStatus.NotMember, null);
            }

            DateTimeOffset? boundary =
                await _groups.GetActiveMemberHistoryAccessFromAsync(
                    scope.ConversationId, caller.Id, cancellationToken);

            if (boundary is null && await _groups.GetActiveMemberRoleAsync(
                    scope.ConversationId, caller.Id, cancellationToken) is null)
            {
                return (AttachmentAuthorizationStatus.NotMember, null);
            }

            if (boundary is not null && scope.MessageCreatedAt < boundary)
            {
                // The attachment message predates the caller's current
                // membership interval — not authorized (D2).
                return (AttachmentAuthorizationStatus.NotMember, null);
            }

            // Round 7.4: the caller's per-user history deletion
            // boundary — attachments on messages at or before the
            // boundary are not authorized for this caller.
            if (await IsHiddenByDeletionBoundaryAsync(
                    caller.Id, scope.ConversationId, messageId,
                    cancellationToken))
            {
                return (AttachmentAuthorizationStatus.NotMember, null);
            }

            // M7-02: the caller hid THIS message for themselves (same
            // per-message rule as the PRIVATE path).
            if (await _conversations.IsMessageHiddenForUserAsync(
                    messageId, caller.Id, cancellationToken))
            {
                return (AttachmentAuthorizationStatus.NotMember, null);
            }

            return (AttachmentAuthorizationStatus.Allowed, scope.StorageName);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or DbException)
        {
            _logger.LogError(ex,
                "Attachment download authorization failed for {Username} for message {MessageId}.",
                callerUsername, messageId);

            return (AttachmentAuthorizationStatus.Unavailable, null);
        }
    }

    private async Task<AccountRecord?> ResolveCallerAsync(
        string callerUsername,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _accounts.FindByUsernameAsync(
                callerUsername, cancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or DbException)
        {
            _logger.LogError(ex,
                "Attachment authorization failed resolving caller {Username}.",
                callerUsername);

            return null;
        }
    }
}
