using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.list_bans" (approved ban decision): an ACTIVE
/// member of a live GROUP lists the group's ACTIVE bans.
///
/// Business rules:
/// - only AUTHENTICATED users may call — the caller id ALWAYS
///   resolves from the authenticated identity, never from a
///   client-supplied field;
/// - the caller must be an ACTIVE member of the requested group —
///   non-members, former members and PRIVATE / nonexistent /
///   soft-deleted conversations are all rejected with one generic
///   outcome (no enumeration of other groups' bans);
/// - the response carries PUBLIC data only: username, display name
///   (from the 1:1 user_profiles row), optional reason and the
///   banned-at timestamp. Never account ids.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupsListBansHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.GroupsListBans;

    public GroupsListBansHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        ILogger<GroupsListBansHandler> logger)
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
                false, Contracts.GroupManagementStatus.Unauthorized,
                "Authentication required.", "", []);
            return;
        }

        if (!TryGetPayload<Contracts.GroupsListBansRequest>(
                message, out var request,
                nameof(Contracts.GroupsListBansRequest.ConversationId)) ||
            request!.ConversationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.InvalidRequest,
                "A conversation id is required.", "", []);
            return;
        }

        AccountRecord? caller;

        try
        {
            caller = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group ban list failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not load the ban list. Please try again.",
                "", []);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unauthorized,
                "Authentication required.", "", []);
            return;
        }

        IReadOnlyList<GroupBanDetail>? bans;

        try
        {
            bans = await _groups.ListBansAsync(
                request.ConversationId, caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group ban list failed for {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not load the ban list. Please try again.",
                "", []);
            return;
        }

        if (bans is null)
        {
            // One generic outcome for non-member / former-member /
            // non-GROUP / soft-deleted — no enumeration.
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.NotMember,
                "You are not an active member of this group.", "", []);
            return;
        }

        CreatedGroup? group = await _groups.FindGroupByIdAsync(
            request.ConversationId, context.CancellationToken);

        var items = bans
            .Select(b => new Contracts.GroupBanItem(
                b.Username,
                b.DisplayName,
                b.Reason,
                b.BannedAtUtc))
            .ToList();

        Logger.LogInformation(
            "User {Username} listed {Count} ban(s) of conversation {ConversationId}.",
            context.AuthenticatedUsername, items.Count,
            request.ConversationId);

        SendResult(context, message.RequestId,
            true, Contracts.GroupBanStatus.Ok,
            "Ban list loaded.",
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
        List<Contracts.GroupBanItem> bans)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsListBansResult,
            requestId,
            new Contracts.GroupsListBansResult(
                success, errorCode, messageText, groupName, bans)));
    }
}
