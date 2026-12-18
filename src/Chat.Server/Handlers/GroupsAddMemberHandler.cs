using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.add_member" (Round 4 UI): DIRECT addition of a
/// user into a live GROUP — no invitation, no admin approval.
///
/// Round 4 membership policy (approved):
/// - the group creator and every ACTIVE member (ADMIN or MEMBER) may
///   add other users directly; the target does NOT need to accept an
///   invitation, request to join or wait for admin approval;
/// - only AUTHENTICATED users may add — the caller id ALWAYS resolves
///   from the authenticated identity, never from a client-supplied
///   field;
/// - the target is resolved server-side from the username using the
///   existing account normalization (trim + uppercase invariant);
///   client-supplied account ids are never trusted;
/// - a user cannot add themselves (compared by resolved account ids,
///   so a case-variant of the caller's own username is still
///   rejected);
/// - a user who is already an ACTIVE member cannot be added again; a
///   past membership (left_at != NULL) does not block — rejoin
///   creates a NEW membership interval per the history policy;
/// - the group must be a live GROUP (PRIVATE, nonexistent and
///   soft-deleted conversations are rejected — no enumeration);
/// - MaxMembers (50) is enforced under the conversation-row lock;
/// - the new member gets the MEMBER role and a fresh
///   history_access_from interval (history policy);
/// - after the commit the ONLINE ACTIVE members (including the new
///   member) receive a member_added push event (O3/O5 semantics).
///
/// The legacy invitation endpoints (groups.invite /
/// groups.respond_invitation / groups.review_invitation) remain
/// registered and keep their full authorization — this handler never
/// bypasses them; it is an additional, stricter path.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupsAddMemberHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly IUserProfileRepository _profiles;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsAddMember;

    public GroupsAddMemberHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        IUserProfileRepository profiles,
        GroupEventPublisher events,
        ILogger<GroupsAddMemberHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _accounts = accounts;
        _profiles = profiles;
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
                false, Contracts.GroupAddMemberStatus.Unauthorized,
                "Authentication required.", "", 0);
            return;
        }

        if (!TryGetPayload<Contracts.GroupsAddMemberRequest>(
                message, out var request,
                nameof(Contracts.GroupsAddMemberRequest.ConversationId),
                nameof(Contracts.GroupsAddMemberRequest.TargetUsername)) ||
            request!.TargetUsername is null ||
            request.ConversationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.InvalidRequest,
                "A conversation id and a target username are required.",
                "", 0);
            return;
        }

        string targetUsername = request.TargetUsername.Trim();

        if (targetUsername.Length == 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.InvalidRequest,
                "A target username is required.", "", 0);
            return;
        }

        // Resolve BOTH identities from the database using the
        // existing normalization (trim + uppercase invariant). The
        // caller comes from the authenticated session; the target
        // from the username — never a client-supplied id.
        AccountRecord? caller;
        AccountRecord? target;

        try
        {
            caller = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);

            target = await _accounts.FindByUsernameAsync(
                targetUsername, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group add-member failed resolving accounts for {Username} -> {Target}.",
                context.AuthenticatedUsername, targetUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.Unavailable,
                "Could not add the member. Please try again.", "", 0);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.Unauthorized,
                "Authentication required.", "", 0);
            return;
        }

        if (target is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.TargetNotFound,
                "User not found.", "", 0);
            return;
        }

        // Compare resolved ids, not username strings — a case-variant
        // of the caller's own username is still a self-add.
        if (target.Id == caller.Id)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.SelfAdd,
                "You cannot add yourself.", "", 0);
            return;
        }

        GroupManagementOutcome outcome;

        try
        {
            outcome = await _groups.AddMemberAsync(
                request.ConversationId, caller.Id, target.Id,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group add-member by {Username} into conversation {ConversationId} failed.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupAddMemberStatus.Unavailable,
                "Could not add the member. Please try again.", "", 0);
            return;
        }

        switch (outcome)
        {
            case GroupManagementOutcome.Success:
                Logger.LogInformation(
                    "User {Username} added {Target} into conversation {ConversationId}.",
                    context.AuthenticatedUsername, target.Username,
                    request.ConversationId);

                SendResult(context, message.RequestId,
                    true, Contracts.GroupAddMemberStatus.Ok,
                    "Member added.", target.Username,
                    request.ConversationId);

                // O3/O5: notify the ONLINE ACTIVE members (including
                // the new member) AFTER the commit. The actor is
                // excluded (they got the ACK).
                CreatedGroup? group = await _groups.FindGroupByIdAsync(
                    request.ConversationId, context.CancellationToken);

                if (group is not null)
                {
                    // RULE 15: the system notification renders display
                    // names, never login usernames. A missing profile
                    // degrades to an empty display name — the client
                    // falls back to a neutral label; delivery is never
                    // blocked by this lookup.
                    string actorDisplayName = await ResolveDisplayNameAsync(
                        caller.Id, context.CancellationToken);
                    string targetDisplayName = await ResolveDisplayNameAsync(
                        target.Id, context.CancellationToken);

                    // GROUP SYSTEM NOTIFICATIONS: the event is ALSO
                    // persisted as a durable SYSTEM row in the group
                    // history (server-formatted Vietnamese text from
                    // display names — RULE 15) and pushed to online
                    // members as a groups.received event with the real
                    // message id.
                    string systemText =
                        $"{ResolveDisplayName(actorDisplayName)} đã thêm {ResolveDisplayName(targetDisplayName)} vào nhóm";

                    await _events.PublishAsync(
                        Contracts.GroupEventTypes.MemberAdded,
                        request.ConversationId,
                        group.Name,
                        context.AuthenticatedUsername!,
                        target.Username,
                        cancellationToken: context.CancellationToken,
                        actorDisplayName: actorDisplayName,
                        targetDisplayName: targetDisplayName,
                        actorAccountId: caller.Id,
                        systemText: systemText);
                }

                break;

            case GroupManagementOutcome.GroupNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupAddMemberStatus.GroupNotFound,
                    "Group not found.", "", 0);
                break;

            case GroupManagementOutcome.NotMember:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupAddMemberStatus.NotMember,
                    "Only active group members can add members.", "", 0);
                break;

            case GroupManagementOutcome.TargetNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupAddMemberStatus.TargetNotFound,
                    "User not found.", "", 0);
                break;

            case GroupManagementOutcome.NotActiveMember:
                // The repository maps both self-add and
                // already-an-ACTIVE-member here; the handler already
                // rejected self-add by id, so this is AlreadyMember.
                SendResult(context, message.RequestId,
                    false, Contracts.GroupAddMemberStatus.AlreadyMember,
                    "This user is already a member of the group.", "", 0);
                break;

            case GroupManagementOutcome.AdminLimitReached:
                // The repository reuses this outcome for the
                // MaxMembers capacity rejection in the add path.
                SendResult(context, message.RequestId,
                    false, Contracts.GroupAddMemberStatus.GroupFull,
                    "The group already has the maximum number of members.",
                    "", 0);
                break;

            case GroupManagementOutcome.InvalidRequest:
                // The repository maps the ACTIVE-ban rejection here
                // (approved ban decision): a banned user cannot be
                // re-added until the ADMIN lifts the ban.
                SendResult(context, message.RequestId,
                    false, Contracts.GroupBanStatus.AlreadyBanned,
                    "This user is banned from the group.", "", 0);
                break;

            case GroupManagementOutcome.Failed:
            default:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupAddMemberStatus.Unavailable,
                    "Could not add the member. Please try again.", "", 0);
                break;
        }
    }

    private async Task<string> ResolveDisplayNameAsync(
        long accountId,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await _profiles.GetByUserIdAsync(
                accountId, cancellationToken))?.DisplayName ?? "";
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or DbException)
        {
            return "";
        }
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        string targetUsername,
        long conversationId)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsAddMemberResult,
            requestId,
            new Contracts.GroupsAddMemberResult(
                success, errorCode, messageText,
                conversationId, targetUsername)));
    }
}
