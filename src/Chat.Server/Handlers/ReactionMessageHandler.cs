using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "messages.reaction_set" (M7-01): an authenticated ACTIVE
/// member sets, replaces or removes their ONE reaction on a message
/// (PRIVATE or GROUP).
///
/// Business rules (approved decision, docs/DECISION_OVERRIDES.md):
/// - EXPLICIT desired-state semantics — the request carries the
///   desired emoji or an explicit remove; the server NEVER toggles on
///   a retried request (the UI interprets clicking the same emoji as
///   removal and sends the remove form). A retried identical request
///   is idempotent: the same row state results.
/// - one emoji per user per message: the composite PK
///   (message_id, user_id) plus the repository's atomic upsert
///   guarantee that two concurrent sessions of the same account can
///   never create duplicate rows or inflate counts.
/// - only reactions in the packaged emoji catalog are accepted
///   (M7-01 full catalog: every RGI emoji of the pinned Twemoji
///   release — skin tones, flags and ZWJ sequences are distinct
///   reactions; the legacy six remain a subset) — anything else is
///   invalid_request.
/// - authorization reuses the history visibility rules: ACTIVE
///   membership of a live conversation, live non-SYSTEM message in
///   THAT conversation, within the caller's visible range (per-user
///   hide boundary; GROUP history_access_from). Inaccessible targets
///   share generic codes — no disclosure of why.
/// - the ACK carries the SHARED counts (identical for everyone) and
///   the CALLER's own emoji; the push to other viewers carries the
///   same shared counts but the RECIPIENT's own emoji.
/// - pushes are sent only AFTER the commit, only to ONLINE authorized
///   viewers (group pushes inside the delivery gate; the actor is
///   excluded — their ACK already updated their UI).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class ReactionMessageHandler : MessageHandlerBase
{
    private readonly IMessageRepository _messages;
    private readonly IAccountRepository _accounts;
    private readonly IConversationRepository _conversations;
    private readonly IGroupRepository _groups;
    private readonly SessionManager _sessions;
    private readonly IGroupDeliveryCoordinator _delivery;

    public override string MessageType => MessageTypes.MessagesReactionSet;

    public ReactionMessageHandler(
        IMessageRepository messages,
        IAccountRepository accounts,
        IConversationRepository conversations,
        IGroupRepository groups,
        SessionManager sessions,
        IGroupDeliveryCoordinator delivery,
        ILogger<ReactionMessageHandler> logger)
        : base(logger)
    {
        _messages = messages;
        _accounts = accounts;
        _conversations = conversations;
        _groups = groups;
        _sessions = sessions;
        _delivery = delivery;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendResult(context, message.RequestId,
                false, Contracts.ReactionStatus.Unauthorized,
                "Authentication required.", 0, 0, null, null);
            return;
        }

        if (!TryGetPayload<Contracts.ReactionSetRequest>(
                message, out var request,
                nameof(Contracts.ReactionSetRequest.ConversationId),
                nameof(Contracts.ReactionSetRequest.MessageId)) ||
            request!.ConversationId <= 0 ||
            request.MessageId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.ReactionStatus.InvalidRequest,
                "A conversation id and a message id are required.",
                0, 0, null, null);
            return;
        }

        // Normalize the desired state: null/whitespace = remove.
        string? desired = string.IsNullOrWhiteSpace(request.Emoji)
            ? null
            : request.Emoji.Trim();

        if (desired is not null &&
            !EfMessageRepository.IsReactionSupported(desired))
        {
            SendResult(context, message.RequestId,
                false, Contracts.ReactionStatus.InvalidRequest,
                "Emoji not allowed.", 0, 0, null, null);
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
                "Reaction failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.ReactionStatus.Unavailable,
                "Could not update the reaction. Please try again.",
                0, 0, null, null);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.ReactionStatus.Unauthorized,
                "Authentication required.", 0, 0, null, null);
            return;
        }

        // Resolve the conversation type so the repository applies the
        // right visible-range rule. A PRIVATE id and a GROUP id share
        // the same number space; the repository verifies the pairing
        // (message must belong to THIS conversation) inside the
        // transaction, so a wrong isGroup guess degrades to a generic
        // rejection — never a wrong authorization.
        bool isGroup = await IsGroupConversationAsync(
            request.ConversationId, context.CancellationToken);

        ReactionSetStatus status;

        try
        {
            status = await _messages.SetReactionAsync(
                request.ConversationId,
                request.MessageId,
                caller.Id,
                desired,
                isGroup,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Reaction failed for caller {Username} on message {MessageId}.",
                context.AuthenticatedUsername, request.MessageId);

            SendResult(context, message.RequestId,
                false, Contracts.ReactionStatus.Unavailable,
                "Could not update the reaction. Please try again.",
                0, 0, null, null);
            return;
        }

        switch (status)
        {
            case ReactionSetStatus.ConversationNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.ReactionStatus.ConversationNotFound,
                    "Conversation not found.", 0, 0, null, null);
                return;

            case ReactionSetStatus.NotMember:
                SendResult(context, message.RequestId,
                    false, Contracts.ReactionStatus.NotMember,
                    "Only active members can react.", 0, 0, null, null);
                return;

            case ReactionSetStatus.MessageNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.ReactionStatus.MessageNotFound,
                    "Message not found.", 0, 0, null, null);
                return;

            case ReactionSetStatus.Failed:
                SendResult(context, message.RequestId,
                    false, Contracts.ReactionStatus.Unavailable,
                    "Could not update the reaction. Please try again.",
                    0, 0, null, null);
                return;
        }

        // Committed. Build the SHARED summary (identical for every
        // viewer) plus the caller's own emoji for the ACK.
        Dictionary<long, ReactionSummary> summaries;

        try
        {
            summaries = await _messages.GetReactionSummariesAsync(
                [request.MessageId], caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            // The reaction IS committed; a summary read failure must
            // not fail the operation — ACK success with an empty
            // summary (the client reconciles from the next push or
            // history reload).
            Logger.LogWarning(ex,
                "Reaction committed on message {MessageId} but the summary read failed.",
                request.MessageId);

            SendResult(context, message.RequestId,
                true, Contracts.ReactionStatus.Ok,
                "Reaction updated.", request.MessageId,
                request.ConversationId, [], null);
            return;
        }

        ReactionSummary summary = summaries.TryGetValue(
            request.MessageId, out var s)
                ? s
                : new ReactionSummary([], null);

        List<Contracts.ReactionCountItem> sharedCounts = summary.Counts
            .Select(c => new Contracts.ReactionCountItem(c.Emoji, c.Count))
            .ToList();

        SendResult(context, message.RequestId,
            true, Contracts.ReactionStatus.Ok,
            "Reaction updated.", request.MessageId,
            request.ConversationId, sharedCounts, summary.ViewerEmoji);

        // Post-commit push to OTHER online authorized viewers. The
        // actor is excluded (their ACK already updated their UI) —
        // no double-count from ACK + push.
        await PushReactionUpdatedAsync(
            context, request.ConversationId, request.MessageId,
            isGroup, sharedCounts, caller.Id);
    }

    /// <summary>
    /// Returns true when the conversation is a live GROUP row (used to
    /// select the visible-range rule). A nonexistent/soft-deleted row
    /// returns false — the repository rejects it either way.
    /// </summary>
    private async Task<bool> IsGroupConversationAsync(
        long conversationId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _groups.FindGroupByIdAsync(
                conversationId, cancellationToken) is not null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            // Degrade to the PRIVATE rule; the repository's own
            // conversation-type verification remains authoritative.
            Logger.LogWarning(ex,
                "Could not resolve conversation type for {ConversationId}.",
                conversationId);
            return false;
        }
    }

    /// <summary>
    /// Pushes "messages.reaction_updated" to ONLINE authorized viewers
    /// after the commit. PRIVATE: the other participant's session.
    /// GROUP: every online ACTIVE member except the actor, inside the
    /// delivery gate (same ordering as the group send path). Each
    /// recipient's payload carries the SHARED counts and THAT
    /// recipient's own emoji — never another viewer's selection.
    /// </summary>
    private async Task PushReactionUpdatedAsync(
        IMessageContext context,
        long conversationId,
        long messageId,
        bool isGroup,
        IReadOnlyList<Contracts.ReactionCountItem> counts,
        long callerId)
    {
        try
        {
            if (isGroup)
            {
                await _delivery.WithDeliveryGateAsync(
                    conversationId,
                    async () =>
                    {
                        IReadOnlyList<string> memberUsernames =
                            await _groups.GetActiveMemberUsernamesAsync(
                                conversationId, context.CancellationToken);

                        int delivered = 0;

                        foreach (string username in memberUsernames)
                        {
                            // Skip the actor: the ACK already updated
                            // their UI (no double-count ACK + push).
                            if (string.Equals(
                                    username, context.AuthenticatedUsername,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            if (await TryPushToViewerAsync(
                                    username, conversationId, messageId,
                                    isGroup, counts, context.CancellationToken))
                            {
                                delivered++;
                            }
                        }

                        return delivered;
                    },
                    context.CancellationToken);
            }
            else
            {
                string? otherUsername =
                    await _conversations.GetOtherMemberUsernameAsync(
                        conversationId, callerId, context.CancellationToken);

                if (otherUsername is not null)
                {
                    await TryPushToViewerAsync(
                        otherUsername, conversationId, messageId,
                        isGroup, counts, context.CancellationToken);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            // The reaction IS committed and the caller ACKed; a
            // delivery failure must not fail the operation.
            Logger.LogError(ex,
                "Reaction committed on message {MessageId} but the push failed for conversation {ConversationId}.",
                messageId, conversationId);
        }
    }

    /// <summary>Builds and sends one recipient's push. Returns false
    /// when the recipient is offline or the per-recipient emoji
    /// lookup fails (delivery is best-effort; offline viewers
    /// reconcile via history).</summary>
    private async Task<bool> TryPushToViewerAsync(
        string username,
        long conversationId,
        long messageId,
        bool isGroup,
        IReadOnlyList<Contracts.ReactionCountItem> counts,
        CancellationToken cancellationToken)
    {
        IChatSession? session = _sessions.Get(username);

        if (session is null)
            return false;

        // Per-recipient own-emoji: resolve the viewer's account, then
        // read their reaction. A failure degrades to null (no own
        // highlight) — delivery is never blocked by this lookup.
        string? viewerEmoji = null;

        try
        {
            AccountRecord? viewer = await _accounts.FindByUsernameAsync(
                username, cancellationToken);

            if (viewer is not null)
            {
                Dictionary<long, ReactionSummary> viewerSummaries =
                    await _messages.GetReactionSummariesAsync(
                        [messageId], viewer.Id, cancellationToken);

                viewerEmoji = viewerSummaries.TryGetValue(
                    messageId, out var vs)
                        ? vs.ViewerEmoji
                        : null;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogWarning(ex,
                "Could not resolve viewer emoji for {Username} on message {MessageId}.",
                username, messageId);
        }

        return session.TrySend(ChatMessageExtensions.Create(
            MessageTypes.MessagesReactionUpdated,
            string.Empty,
            new Contracts.ReactionUpdatedEvent(
                messageId,
                conversationId,
                isGroup,
                counts,
                viewerEmoji)));
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        long messageId,
        long conversationId,
        IReadOnlyList<Contracts.ReactionCountItem>? counts,
        string? myEmoji)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.MessagesReactionResult,
            requestId,
            new Contracts.ReactionResult(
                success,
                errorCode,
                messageText,
                messageId,
                conversationId,
                counts,
                myEmoji)));
    }
}
