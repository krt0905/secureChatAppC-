using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "messages.delete" (M7-02): an authenticated ACTIVE member
/// deletes a BATCH of messages in one conversation, in one of two
/// modes with distinct semantics.
///
/// Business rules (approved M7-02 decision):
/// - "for_me" — per-user hiding: one message_deletions row per
///   (message, caller). The shared message, its reactions and its
///   attachments stay untouched for every other viewer. NEVER pushed
///   to other accounts (account-private state); the caller's ACK is
///   the only notification.
/// - "for_everyone" — recall: recalled_at is set on every target in
///   place (stable id + chronological position preserved). ONLY the
///   original sender may recall; a mixed-owner batch is rejected
///   completely (Forbidden) — never silently downgraded to "for_me".
///   After the commit, ONLINE authorized viewers receive the
///   "messages.deleted" push and replace the row with the neutral
///   "Tin nhắn đã được thu hồi" placeholder; offline viewers see the
///   recalled state on their next history load.
/// - Batch atomicity: the repository validates the COMPLETE batch
///   inside ONE transaction — any invalid/inaccessible/foreign target
///   rejects the whole batch with nothing written.
/// - Idempotency: repeating an already-applied deletion succeeds and
///   reports the same ids (no duplicate rows, no duplicate pushes —
///   the recall UPDATE only touches live rows).
/// - Bounded batch: MaxBatchSize (50) matches the history page limit
///   convention; oversized or empty batches are invalid_request.
/// - SYSTEM rows (durable group event records) and soft-deleted
///   messages are never deletable.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class MessagesDeleteHandler : MessageHandlerBase
{
    /// <summary>Batch bound, consistent with the history page limit
    /// (1..50) — a deletion request can never exceed one page of
    /// history.</summary>
    public const int MaxBatchSize = 50;

    private readonly IMessageRepository _messages;
    private readonly IAccountRepository _accounts;
    private readonly IConversationRepository _conversations;
    private readonly IGroupRepository _groups;
    private readonly SessionManager _sessions;
    private readonly IGroupDeliveryCoordinator _delivery;

    public override string MessageType => MessageTypes.MessagesDelete;

    public MessagesDeleteHandler(
        IMessageRepository messages,
        IAccountRepository accounts,
        IConversationRepository conversations,
        IGroupRepository groups,
        SessionManager sessions,
        IGroupDeliveryCoordinator delivery,
        ILogger<MessagesDeleteHandler> logger)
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
                false, Contracts.MessageDeleteStatus.Unauthorized,
                "Authentication required.", 0, "for_me", []);
            return;
        }

        if (!TryGetPayload<Contracts.MessagesDeleteRequest>(
                message, out var request,
                nameof(Contracts.MessagesDeleteRequest.ConversationId),
                nameof(Contracts.MessagesDeleteRequest.MessageIds),
                nameof(Contracts.MessagesDeleteRequest.Mode)) ||
            request!.ConversationId <= 0 ||
            request.MessageIds is null ||
            request.MessageIds.Count == 0 ||
            request.MessageIds.Count > MaxBatchSize ||
            request.MessageIds.Any(id => id <= 0))
        {
            SendResult(context, message.RequestId,
                false, Contracts.MessageDeleteStatus.InvalidRequest,
                $"A conversation id and 1..{MaxBatchSize} message ids are required.",
                0, "for_me", []);
            return;
        }

        // Normalize the mode; unknown modes are invalid_request (never
        // silently mapped to a safer default — the client must know).
        bool forEveryone;
        switch (request.Mode)
        {
            case "for_me":
                forEveryone = false;
                break;
            case "for_everyone":
                forEveryone = true;
                break;
            default:
                SendResult(context, message.RequestId,
                    false, Contracts.MessageDeleteStatus.InvalidRequest,
                    "Mode must be 'for_me' or 'for_everyone'.",
                    0, "for_me", []);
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
                "Deletion failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.MessageDeleteStatus.Unavailable,
                "Could not delete the messages. Please try again.",
                0, request.Mode, []);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.MessageDeleteStatus.Unauthorized,
                "Authentication required.", 0, request.Mode, []);
            return;
        }

        // Resolve the conversation type so the repository applies the
        // right visible-range rule. The repository verifies the
        // (conversation, message) pairing inside the transaction, so a
        // wrong isGroup guess degrades to a generic rejection — never
        // a wrong authorization.
        bool isGroup = await IsGroupConversationAsync(
            request.ConversationId, context.CancellationToken);

        MessageDeletionOutcome outcome;

        try
        {
            outcome = await _messages.DeleteMessagesAsync(
                request.ConversationId,
                request.MessageIds,
                caller.Id,
                forEveryone,
                isGroup,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Deletion failed for caller {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.MessageDeleteStatus.Unavailable,
                "Could not delete the messages. Please try again.",
                0, request.Mode, []);
            return;
        }

        switch (outcome.Status)
        {
            case MessageDeletionStatus.ConversationNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.MessageDeleteStatus.ConversationNotFound,
                    "Conversation not found.", 0, request.Mode, []);
                return;

            case MessageDeletionStatus.NotMember:
                SendResult(context, message.RequestId,
                    false, Contracts.MessageDeleteStatus.NotMember,
                    "Only active members can delete messages.",
                    0, request.Mode, []);
                return;

            case MessageDeletionStatus.MessageNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.MessageDeleteStatus.MessageNotFound,
                    "One or more messages were not found.",
                    0, request.Mode, []);
                return;

            case MessageDeletionStatus.Forbidden:
                SendResult(context, message.RequestId,
                    false, Contracts.MessageDeleteStatus.Forbidden,
                    "You can only delete your own messages for everyone.",
                    0, request.Mode, []);
                return;

            case MessageDeletionStatus.Failed:
                SendResult(context, message.RequestId,
                    false, Contracts.MessageDeleteStatus.Unavailable,
                    "Could not delete the messages. Please try again.",
                    0, request.Mode, []);
                return;
        }

        // Committed. ACK the caller with the applied ids (retries are
        // idempotent — the same set is reported again).
        SendResult(context, message.RequestId,
            true, Contracts.MessageDeleteStatus.Ok,
            "Messages deleted.",
            0, request.Mode, outcome.DeletedIds);

        // Post-commit push — ONLY for recall ("for_everyone"). A
        // per-user hide is account-private: no other account is ever
        // notified. The actor is excluded (their ACK already updated
        // their UI); the sender's other sessions receive the same
        // event shape (single-session server: the ACK covers them).
        if (forEveryone)
        {
            await PushMessagesDeletedAsync(
                context, request.ConversationId, outcome.DeletedIds,
                isGroup, caller.Id);
        }
    }

    /// <summary>
    /// Returns true when the conversation is a live GROUP row (same
    /// resolution rule as ReactionMessageHandler).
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
    /// Pushes "messages.deleted" (RequestId empty) to ONLINE authorized
    /// viewers after the recall commit. PRIVATE: the other
    /// participant's session. GROUP: every online ACTIVE member except
    /// the actor, inside the delivery gate (same ordering as the group
    /// send path). Best-effort — offline viewers reconcile via
    /// history (the recalled state is persisted on the row).
    /// </summary>
    private async Task PushMessagesDeletedAsync(
        IMessageContext context,
        long conversationId,
        IReadOnlyList<long> messageIds,
        bool isGroup,
        long senderAccountId)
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
                            // their UI.
                            if (string.Equals(
                                    username, context.AuthenticatedUsername,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            if (TryPushToViewer(
                                    username, conversationId, messageIds,
                                    isGroup, senderAccountId))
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
                        conversationId, senderAccountId, context.CancellationToken);

                if (otherUsername is not null)
                {
                    TryPushToViewer(
                        otherUsername, conversationId, messageIds,
                        isGroup, senderAccountId);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            // The recall IS committed and the caller ACKed; a delivery
            // failure must not fail the operation.
            Logger.LogError(ex,
                "Recall committed in conversation {ConversationId} but the push failed.",
                conversationId);
        }
    }

    /// <summary>Sends one recipient's push. Returns false when the
    /// recipient is offline (delivery is best-effort; offline viewers
    /// reconcile via history).</summary>
    private bool TryPushToViewer(
        string username,
        long conversationId,
        IReadOnlyList<long> messageIds,
        bool isGroup,
        long senderAccountId)
    {
        IChatSession? session = _sessions.Get(username);

        if (session is null)
            return false;

        // One event per message id — recipients reconcile per stable
        // MessageId (idempotent: a repeated push for an already
        // recalled id is a no-op on the client).
        foreach (long messageId in messageIds)
        {
            session.TrySend(ChatMessageExtensions.Create(
                MessageTypes.MessagesDeleted,
                string.Empty,
                new Contracts.MessageDeletedEvent(
                    messageId,
                    conversationId,
                    isGroup,
                    senderAccountId)));
        }

        return true;
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        long conversationId,
        string mode,
        IReadOnlyList<long> deletedIds)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.MessagesDeleteResult,
            requestId,
            new Contracts.MessagesDeleteResult(
                success,
                errorCode,
                messageText,
                conversationId,
                mode,
                deletedIds)));
    }
}
