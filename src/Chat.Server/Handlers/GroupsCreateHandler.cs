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

    public override string MessageType => MessageTypes.GroupsCreate;

    public GroupsCreateHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        ILogger<GroupsCreateHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _accounts = accounts;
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

        (GroupCreationStatus status, CreatedGroup? group) =
            await CreateGroupSafeAsync(creator.Id, normalized, context);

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
