using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.list" (Round 3 UI): an authenticated user lists
/// every live GROUP conversation in which they are an ACTIVE member.
///
/// Business rules:
/// - the caller's account id ALWAYS resolves from the authenticated
///   identity, never from a client-supplied field — the request
///   payload is empty and there is no way to address another user's
///   group list;
/// - only ACTIVE memberships in live (non-deleted) GROUP
///   conversations are returned; groups the caller left and
///   soft-deleted groups never appear;
/// - each row carries the caller's OWN role (ADMIN/MEMBER), the
///   group name, a last-message preview and the last activity
///   timestamp; groups without messages still appear;
/// - ordering is by most recent activity, newest first;
/// - read-only query: no membership, message or conversation row is
///   modified.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupsListHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.GroupsList;

    public GroupsListHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        ILogger<GroupsListHandler> logger)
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
                false, Contracts.PrivateStatus.Unauthorized, [],
                "Authentication required.");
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
                "Group list failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable, [],
                "Could not load the group list. Please try again.");
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unauthorized, [],
                "Authentication required.");
            return;
        }

        IReadOnlyList<GroupSummary> groups;

        try
        {
            groups = await _groups.ListActiveGroupsAsync(
                caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group list failed for {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable, [],
                "Could not load the group list. Please try again.");
            return;
        }

        var items = groups
            .Select(g => new Contracts.GroupListItem(
                g.ConversationId,
                g.Name,
                g.Role,
                g.LastMessagePreview,
                g.LastMessageAtUtc))
            .ToList();

        Logger.LogInformation(
            "User {Username} listed {Count} group(s).",
            context.AuthenticatedUsername, items.Count);

        SendResult(context, message.RequestId,
            true, Contracts.PrivateStatus.Ok,
            items,
            items.Count == 0
                ? "You are not a member of any group yet."
                : $"You are a member of {items.Count} group(s).");
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        List<Contracts.GroupListItem> groups,
        string messageText)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsListResult,
            requestId,
            new Contracts.GroupsListResult(
                success, errorCode, messageText, groups)));
    }
}
