using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.members" (Round 4 UI): an ACTIVE member of a live
/// GROUP lists the group's ACTIVE members for the View Members
/// window.
///
/// Business rules:
/// - only AUTHENTICATED users may call — the caller id ALWAYS
///   resolves from the authenticated identity, never from a
///   client-supplied field;
/// - the caller must be an ACTIVE member of the requested group —
///   non-members, former members and PRIVATE / nonexistent /
///   soft-deleted conversations are all rejected with one generic
///   outcome (no enumeration of other groups' membership);
/// - the response carries PUBLIC data only: username, display name
///   (from the 1:1 user_profiles row), role and the online flag
///   resolved from the session manager. Never account ids, emails or
///   membership metadata (history boundaries, read cursors).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupsMembersHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly SessionManager _sessions;

    public override string MessageType => MessageTypes.GroupsMembers;

    public GroupsMembersHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        SessionManager sessions,
        ILogger<GroupsMembersHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _accounts = accounts;
        _sessions = sessions;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.Unauthorized,
                "Authentication required.", "", []);
            return;
        }

        if (!TryGetPayload<Contracts.GroupsMembersRequest>(
                message, out var request,
                nameof(Contracts.GroupsMembersRequest.ConversationId)) ||
            request!.ConversationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.InvalidRequest,
                "A conversation id is required.", "", []);
            return;
        }

        // Resolve the caller's account id from the authenticated
        // identity (never from a client-supplied field).
        AccountRecord? caller;

        try
        {
            caller = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group members list failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.Unavailable,
                "Could not load the member list. Please try again.",
                "", []);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.Unauthorized,
                "Authentication required.", "", []);
            return;
        }

        IReadOnlyList<GroupMemberDetail>? members;

        try
        {
            members = await _groups.ListActiveMemberDetailsAsync(
                request.ConversationId, caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group members list failed for {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.Unavailable,
                "Could not load the member list. Please try again.",
                "", []);
            return;
        }

        if (members is null)
        {
            // One generic outcome for non-member / former-member /
            // non-GROUP / soft-deleted — no enumeration.
            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.NotMember,
                "You are not an active member of this group.", "", []);
            return;
        }

        CreatedGroup? group = await _groups.FindGroupByIdAsync(
            request.ConversationId, context.CancellationToken);

        var items = members
            .Select(m => new Contracts.GroupMemberItem(
                m.Username,
                m.DisplayName,
                m.Role,
                Online: _sessions.Get(m.Username) is not null))
            .ToList();

        Logger.LogInformation(
            "User {Username} listed {Count} member(s) of conversation {ConversationId}.",
            context.AuthenticatedUsername, items.Count,
            request.ConversationId);

        SendResult(context, message.RequestId,
            true, Contracts.GroupAddMemberStatus.Ok,
            "Member list loaded.",
            group?.Name ?? string.Empty,
            items);
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        string groupName,
        List<Contracts.GroupMemberItem> members)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsMembersResult,
            requestId,
            new Contracts.GroupsMembersResult(
                success, errorCode, messageText, groupName, members)));
    }
}
