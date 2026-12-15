using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.create" (M5-T1, P0 GROUP-01): an authenticated
/// user creates a new GROUP conversation.
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - only AUTHENTICATED users may create groups — the creator id
///   ALWAYS resolves from the authenticated identity, never from a
///   client-supplied field;
/// - the conversation type is GROUP (CK_conversations_type);
/// - the creator becomes ADMIN (role = 'ADMIN', joined_at = creation
///   time, left_at = NULL); there is NO separate OWNER role —
///   CK_conversation_members_role allows only ADMIN/MEMBER and the
///   approved decision is "ADMIN and MEMBER only; equal admins";
/// - multiple ADMIN members are supported by the schema (no unique
///   constraint on role); creation adds exactly one ADMIN (creator);
/// - maximum group size is 50 ACTIVE members (GroupRules.MaxMembers);
///   creation adds only the creator (1 active member) so the limit
///   cannot be violated here — it binds future member-add paths;
/// - the group name is validated server-side (1..100 chars after
///   trimming, no control characters — the conversations.name
///   varchar(100) bound);
/// - creation is ATOMIC (conversation + creator membership in one
///   transaction); a failure rolls back and leaves NO orphan
///   conversation or membership;
/// - NO other members are added automatically (M5-T1 rule 10) —
///   invitations/approvals are M5-T2+ scope.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupsCreateHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsCreate;

    public GroupsCreateHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        GroupEventPublisher events,
        ILogger<GroupsCreateHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _accounts = accounts;
        _events = events;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupStatus.Unauthorized,
                "Authentication required.", 0, "", 0);
            return;
        }

        if (!TryGetPayload<Contracts.GroupsCreateRequest>(
                message, out var request,
                nameof(Contracts.GroupsCreateRequest.Name)) ||
            request!.Name is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupStatus.InvalidRequest,
                "Group name is required.", 0, "", 0);
            return;
        }

        string? normalized = GroupRules.NormalizeName(request.Name);

        if (normalized is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupStatus.InvalidName,
                $"Group name must contain 1 to {GroupRules.MaxNameLength} " +
                "characters (no control characters).",
                0, "", 0);
            return;
        }

        // Resolve the creator's account id from the authenticated
        // identity (never from a client-supplied field).
        AccountRecord? creator;
        try
        {
            creator = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group creation failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupStatus.Unavailable,
                "Could not create the group. Please try again.",
                0, "", 0);
            return;
        }

        if (creator is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupStatus.Unauthorized,
                "Authentication required.", 0, "", 0);
            return;
        }

        // ------------------------------------------------------------------
        // Round 5: optional selected members (additive, backward
        // compatible). Null/empty keeps the M5-T1 creator-only path.
        // ------------------------------------------------------------------
        List<long>? memberAccountIds = null;

        if (request.Members is { Count: > 0 } requestedMembers)
        {
            // Duplicates and self-selection are rejected before any
            // account lookup (the client prevents both, but the
            // server never trusts the client).
            var distinct = new List<string>();

            foreach (string raw in requestedMembers)
            {
                string username = raw?.Trim() ?? "";

                if (username.Length == 0)
                {
                    SendResult(context, message.RequestId,
                        false, Contracts.GroupStatus.InvalidMembers,
                        "Danh sách thành viên chứa tên không hợp lệ.", 0, "", 0);
                    return;
                }

                if (string.Equals(
                        username, context.AuthenticatedUsername,
                        StringComparison.OrdinalIgnoreCase))
                {
                    SendResult(context, message.RequestId,
                        false, Contracts.GroupStatus.InvalidMembers,
                        "Bạn không thể thêm chính mình vào nhóm.", 0, "", 0);
                    return;
                }

                if (distinct.Contains(username, StringComparer.OrdinalIgnoreCase))
                {
                    SendResult(context, message.RequestId,
                        false, Contracts.GroupStatus.InvalidMembers,
                        "Danh sách thành viên chứa tên trùng lặp.", 0, "", 0);
                    return;
                }

                distinct.Add(username);
            }

            // MaxMembers includes the creator (approved decision:
            // 50 members/group).
            if (distinct.Count + 1 > GroupRules.MaxMembers)
            {
                SendResult(context, message.RequestId,
                    false, Contracts.GroupStatus.InvalidMembers,
                    $"Nhóm tối đa {GroupRules.MaxMembers} thành viên " +
                    "(kể cả người tạo).", 0, "", 0);
                return;
            }

            // Resolve every selected username to an account id
            // server-side. One unknown user rejects the WHOLE creation
            // (nothing is persisted).
            memberAccountIds = new List<long>(distinct.Count);

            foreach (string username in distinct)
            {
                AccountRecord? member;

                try
                {
                    member = await _accounts.FindByUsernameAsync(
                        username, context.CancellationToken);
                }
                catch (Exception ex) when (
                    ex is InvalidOperationException or DbException)
                {
                    Logger.LogError(ex,
                        "Group creation failed resolving member {Username}.",
                        username);

                    SendResult(context, message.RequestId,
                        false, Contracts.GroupStatus.Unavailable,
                        "Could not create the group. Please try again.",
                        0, "", 0);
                    return;
                }

                if (member is null)
                {
                    SendResult(context, message.RequestId,
                        false, Contracts.GroupStatus.MemberNotFound,
                        $"Không tìm thấy người dùng \"{username}\".", 0, "", 0);
                    return;
                }

                memberAccountIds.Add(member.Id);
            }
        }

        (GroupCreationStatus status, CreatedGroup? group) =
            memberAccountIds is null
                ? await CreateGroupSafeAsync(creator.Id, normalized, context)
                : await CreateGroupWithMembersSafeAsync(
                    creator.Id, normalized, memberAccountIds, context);

        switch (status)
        {
            case GroupCreationStatus.Created:
                Logger.LogInformation(
                    "User {Username} created group {GroupId} '{GroupName}'.",
                    context.AuthenticatedUsername, group!.ConversationId,
                    group.Name);

                SendResult(context, message.RequestId,
                    true, Contracts.GroupStatus.Ok,
                    "Group created.",
                    group.ConversationId, group.Name, creator.Id);

                // Round 5: notify every ONLINE selected member AFTER
                // the commit (O3) so they can chat immediately. The
                // creator is excluded (they got the ACK). Fire-safe:
                // a delivery failure never fails the committed
                // creation.
                if (memberAccountIds is { Count: > 0 })
                {
                    await PublishMemberAddedEventsAsync(context, group);
                }

                break;

            case GroupCreationStatus.CreatorNotFound:
                // The authenticated identity no longer resolves to an
                // account row — treat as an authorization failure.
                SendResult(context, message.RequestId,
                    false, Contracts.GroupStatus.Unauthorized,
                    "Authentication required.", 0, "", 0);
                break;

            case GroupCreationStatus.InvalidName:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupStatus.InvalidName,
                    $"Group name must contain 1 to {GroupRules.MaxNameLength} " +
                    "characters (no control characters).",
                    0, "", 0);
                break;

            default:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupStatus.Unavailable,
                    "Could not create the group. Please try again.",
                    0, "", 0);
                break;
        }
    }

    private async Task<(GroupCreationStatus, CreatedGroup?)> CreateGroupSafeAsync(
        long creatorAccountId,
        string name,
        IMessageContext context)
    {
        try
        {
            return await _groups.CreateGroupAsync(
                creatorAccountId, name, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group creation failed for {Username}.",
                context.AuthenticatedUsername);

            return (GroupCreationStatus.Failed, null);
        }
    }

    /// <summary>Round 5: same failure mapping for the
    /// create-with-members path (one transaction, all-or-nothing).</summary>
    private async Task<(GroupCreationStatus, CreatedGroup?)>
        CreateGroupWithMembersSafeAsync(
            long creatorAccountId,
            string name,
            IReadOnlyList<long> memberAccountIds,
            IMessageContext context)
    {
        try
        {
            return await _groups.CreateGroupWithMembersAsync(
                creatorAccountId, name, memberAccountIds,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group creation with {MemberCount} members failed for {Username}.",
                memberAccountIds.Count, context.AuthenticatedUsername);

            return (GroupCreationStatus.Failed, null);
        }
    }

    /// <summary>Round 5: emits one member_added group event AFTER the
    /// creation COMMIT (O3). The publisher resolves the online ACTIVE
    /// members itself and never leaks the member list; failures are
    /// logged and swallowed — the group is already committed.</summary>
    private async Task PublishMemberAddedEventsAsync(
        IMessageContext context,
        CreatedGroup group)
    {
        try
        {
            await _events.PublishAsync(
                Contracts.GroupEventTypes.MemberAdded,
                group.ConversationId,
                group.Name,
                context.AuthenticatedUsername!,
                targetUsername: null,
                newRole: null,
                context.CancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or DbException)
        {
            Logger.LogWarning(ex,
                "Group {GroupId} created but the member event failed to publish.",
                group.ConversationId);
        }
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        long conversationId,
        string groupName,
        long creatorAccountId)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsCreateResult,
            requestId,
            new Contracts.GroupsCreateResult(
                success, errorCode, messageText,
                conversationId, groupName, creatorAccountId)));
    }
}
