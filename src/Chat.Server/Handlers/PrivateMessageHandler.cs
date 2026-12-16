using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "private.send" (M4-T5, P0 MSG-01): an authenticated user
/// sends a text message to another user.
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - NO friendship requirement and no Message Request — any
///   authenticated user may directly message another;
/// - the sender id ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - self-messaging is rejected ("self_message");
/// - blocking is enforced server-side and BIDIRECTIONALLY for private
///   communication (approved policy change, docs/DECISION_OVERRIDES.md):
///   the message is rejected ("blocked") when EITHER user has blocked
///   the other — IsBlockedAsync(sender, recipient) OR
///   IsBlockedAsync(recipient, sender). The blocked_users table itself
///   remains directional; no reverse row is ever created automatically;
/// - exactly one PRIVATE conversation exists per unordered pair
///   (canonical MIN/MAX ids, unique index UX_conversations_private_pair);
///   it is found or created atomically here;
/// - persistence is idempotent on (sender, operationId) — a retry
///   returns the original message (UX_messages_sender_operation);
/// - save → ACK → forward: the message is persisted BEFORE the sender
///   is ACKed and before the recipient is pushed the
///   "private.received" event. An offline recipient recovers the
///   message via authorized history (private.history_get).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
///
/// M6 final security correction: the persist step uses the
/// block-consistent authorized path (IMessageRepository.SavePrivateTextAsync)
/// — the bidirectional block state is re-checked INSIDE the persist
/// transaction after the FOR SHARE lock on the conversation row, so a
/// block committing between the pre-write checks and the commit can
/// no longer be missed (the same authorization consistency semantics
/// as the PRIVATE attachment path).
/// </summary>
public class PrivateMessageHandler : MessageHandlerBase
{
    /// <summary>Maximum accepted message length (approved decision:
    /// 4000 chars, same bound as global chat).</summary>
    public const int MaxTextLength = 4000;

    private readonly IConversationRepository _conversations;
    private readonly IMessageRepository _messages;
    private readonly IAccountRepository _accounts;
    private readonly IFriendRepository _friends;
    private readonly IUserProfileRepository _profiles;
    private readonly SessionManager _sessions;

    public override string MessageType => MessageTypes.PrivateSend;

    public PrivateMessageHandler(
        IConversationRepository conversations,
        IMessageRepository messages,
        IAccountRepository accounts,
        IFriendRepository friends,
        IUserProfileRepository profiles,
        SessionManager sessions,
        ILogger<PrivateMessageHandler> logger)
        : base(logger)
    {
        _conversations = conversations;
        _messages = messages;
        _accounts = accounts;
        _friends = friends;
        _profiles = profiles;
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
                false, Contracts.PrivateStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        if (!TryGetPayload<Contracts.PrivateSendRequest>(
                message, out var request,
                nameof(Contracts.PrivateSendRequest.OperationId),
                nameof(Contracts.PrivateSendRequest.Text)) ||
            request!.Text is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.InvalidRequest,
                "OperationId and text are required.");
            return;
        }

        if (request.OperationId == Guid.Empty)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.InvalidRequest,
                "OperationId must be a non-empty GUID.");
            return;
        }

        string text = request.Text;

        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.InvalidText,
                $"Message must contain 1 to {MaxTextLength} characters.");
            return;
        }

        // Resolve the sender's account id from the authenticated
        // identity (never from a client-supplied field).
        AccountRecord? sender;
        try
        {
            sender = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Private send failed resolving sender {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not send the message. Please try again.");
            return;
        }

        if (sender is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        // Resolve the target conversation. Two address forms:
        // an existing conversation id, or a recipient username
        // (find-or-create the unique PRIVATE conversation).
        PrivateConversation? conversation;
        string? recipientUsername;

        if (request.ConversationId.HasValue)
        {
            (conversation, recipientUsername) = await ResolveConversationByIdAsync(
                context, message.RequestId, sender.Id, request.ConversationId.Value);

            if (conversation is null)
                return; // error already sent
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.RecipientUsername))
            {
                SendResult(context, message.RequestId,
                    false, Contracts.PrivateStatus.InvalidRequest,
                    "Either conversationId or recipientUsername is required.");
                return;
            }

            recipientUsername = request.RecipientUsername.Trim();

            AccountRecord? recipient;
            try
            {
                recipient = await _accounts.FindByUsernameAsync(
                    recipientUsername, context.CancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbException)
            {
                Logger.LogError(ex,
                    "Private send failed resolving recipient {Recipient}.",
                    recipientUsername);

                SendResult(context, message.RequestId,
                    false, Contracts.PrivateStatus.Unavailable,
                    "Could not send the message. Please try again.");
                return;
            }

            if (recipient is null)
            {
                SendResult(context, message.RequestId,
                    false, Contracts.PrivateStatus.NotFound,
                    "Recipient not found.");
                return;
            }

            if (recipient.Id == sender.Id)
            {
                SendResult(context, message.RequestId,
                    false, Contracts.PrivateStatus.SelfMessage,
                    "You cannot message yourself.");
                return;
            }

            // Bidirectional block check BEFORE any write (approved
            // policy change): private communication is prevented when
            // EITHER user has blocked the other. The blocked_users
            // rows stay directional; no reverse row is created here.
            bool blocked;
            try
            {
                blocked =
                    await _friends.IsBlockedAsync(
                        sender.Id, recipient.Id, context.CancellationToken) ||
                    await _friends.IsBlockedAsync(
                        recipient.Id, sender.Id, context.CancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbException)
            {
                Logger.LogError(ex,
                    "Private send failed checking blocks {Sender} -> {Recipient}.",
                    sender.Id, recipient.Id);

                SendResult(context, message.RequestId,
                    false, Contracts.PrivateStatus.Unavailable,
                    "Could not send the message. Please try again.");
                return;
            }

            if (blocked)
            {
                SendResult(context, message.RequestId,
                    false, Contracts.PrivateStatus.Blocked,
                    "The message could not be delivered.");
                return;
            }

            var (status, created) = await _conversations.FindOrCreatePrivateAsync(
                sender.Id, recipient.Id, context.CancellationToken);

            if (created is null)
            {
                SendResult(context, message.RequestId,
                    false, Contracts.PrivateStatus.Unavailable,
                    "Could not open the conversation. Please try again.");
                return;
            }

            conversation = created;
            recipientUsername = recipient.Username;
        }

        if (conversation is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.NotFound,
                "Conversation not found.");
            return;
        }

        // Bidirectional block check for the conversationId address
        // form too (approved policy change): the other member's id is
        // derived from the canonical pair stored on the conversation.
        long otherMemberId = conversation.UserLowId == sender.Id
            ? conversation.UserHighId
            : conversation.UserLowId;

        bool blockedById;
        try
        {
            blockedById =
                await _friends.IsBlockedAsync(
                    sender.Id, otherMemberId, context.CancellationToken) ||
                await _friends.IsBlockedAsync(
                    otherMemberId, sender.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Private send failed checking blocks {Sender} -> {Recipient} (conversation {ConversationId}).",
                sender.Id, otherMemberId, conversation.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not send the message. Please try again.");
            return;
        }

        if (blockedById)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Blocked,
                "The message could not be delivered.");
            return;
        }

        // Persist FIRST (save → ACK → forward). Idempotent on
        // (sender, operationId): a retry returns the original row.
        // M6 final security correction: the persist is now the
        // block-consistent authorized path (SavePrivateTextAsync) —
        // the FOR SHARE lock on the conversation row, the idempotency
        // probe and a bidirectional block RE-CHECK run in ONE
        // transaction, so a block committing between the pre-write
        // checks above and the persist's linearization point is
        // caught and the message is never committed after a
        // conflicting block. The pre-write checks above remain as a
        // fast-fail; the in-transaction re-check is the binding one.
        PrivateSendAuthorization authorization;

        try
        {
            authorization = await _messages.SavePrivateTextAsync(
                conversation.ConversationId,
                sender.Id,
                request.OperationId,
                text,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Saving private message failed for user {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, conversation.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not save the message. Please try again.");
            return;
        }

        if (authorization.Status == PrivateSendAuthorizationStatus.Failed)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not save the message. Please try again.");
            return;
        }

        if (authorization.Status == PrivateSendAuthorizationStatus.ConversationNotFound)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.NotFound,
                "Conversation not found.");
            return;
        }

        if (authorization.Status == PrivateSendAuthorizationStatus.Blocked)
        {
            // A block committed between the pre-write check and the
            // persist's linearization point. Same generic wire code as
            // the pre-write rejection — the sender is never told WHO
            // blocked them.
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Blocked,
                "The message could not be delivered.");
            return;
        }

        if (authorization.Status == PrivateSendAuthorizationStatus.SenderNotFound)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        SavedPrivateMessage? saved = authorization.Message;

        if (saved is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not save the message. Please try again.");
            return;
        }

        // M4-T5.1: an operationId identifies exactly one logical
        // operation. A retry that reused it for a DIFFERENT message
        // (different text or conversation) is rejected — never ACKed
        // with the original row's success.
        if (saved.IsConflict)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.OperationConflict,
                "This operationId was already used for a different message.");
            return;
        }

        // ACK the sender with the persisted ids.
        SendResult(context, message.RequestId,
            true, Contracts.PrivateStatus.Ok,
            saved.WasDuplicate ? "Message already delivered." : "Message sent.",
            saved.Id,
            saved.ConversationId,
            request.OperationId,
            saved.CreatedAt);

        // Forward to the ONLINE recipient only (single active session
        // per account). Offline recipients recover via history.
        // M4-T5.1: an idempotent retry (WasDuplicate) must NOT push a
        // second "private.received" event — the recipient already got
        // the original forward.
        if (!saved.WasDuplicate && !string.IsNullOrWhiteSpace(recipientUsername))
        {
            var recipientSession = _sessions.Get(recipientUsername);

            if (recipientSession is not null)
            {
                // Username privacy (P0): resolve the sender's display
                // name for the push event. A missing profile (or a
                // transient read failure) degrades to an empty display
                // name — the client falls back to a neutral label;
                // delivery is never blocked by this lookup.
                string senderDisplayName = "";

                try
                {
                    senderDisplayName =
                        (await _profiles.GetByUserIdAsync(
                            sender.Id, context.CancellationToken))?.DisplayName ?? "";
                }
                catch (Exception ex) when (
                    ex is InvalidOperationException or DbException)
                {
                    Logger.LogWarning(ex,
                        "Could not resolve display name for sender {Username}.",
                        context.AuthenticatedUsername);
                }

                recipientSession.TrySend(ChatMessageExtensions.Create(
                    MessageTypes.PrivateReceived,
                    string.Empty,
                    new Contracts.PrivateReceivedEvent(
                        saved.Id,
                        saved.ConversationId,
                        sender.Id,
                        context.AuthenticatedUsername!,
                        saved.Text,
                        saved.CreatedAt,
                        "TEXT",
                        senderDisplayName)));
            }
        }

        Logger.LogInformation(
            "Saved private message {MessageId} from {Username} in conversation {ConversationId}.",
            saved.Id, context.AuthenticatedUsername, saved.ConversationId);
    }

    /// <summary>
    /// Resolves a caller-supplied conversation id: the conversation
    /// must be a live PRIVATE one and the caller an active participant.
    /// Returns the recipient's username (the other member) for the
    /// online-forward step, or null (after sending an error) on failure.
    /// </summary>
    private async Task<(PrivateConversation?, string?)> ResolveConversationByIdAsync(
        IMessageContext context,
        string requestId,
        long senderId,
        long conversationId)
    {
        PrivateConversation? conversation;
        bool participant;
        string? recipientUsername;

        try
        {
            conversation = await _conversations.FindPrivateByIdAsync(
                conversationId, context.CancellationToken);

            participant = conversation is not null &&
                await _conversations.IsParticipantAsync(
                    conversationId, senderId, context.CancellationToken);

            recipientUsername = participant
                ? await _conversations.GetOtherMemberUsernameAsync(
                    conversationId, senderId, context.CancellationToken)
                : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Private send failed checking conversation {ConversationId}.",
                conversationId);

            SendResult(context, requestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not send the message. Please try again.");
            return (null, null);
        }

        if (conversation is null || !participant)
        {
            // Not a participant (or the conversation does not exist):
            // one generic code, no enumeration of other conversations.
            SendResult(context, requestId,
                false, Contracts.PrivateStatus.NotFound,
                "Conversation not found.");
            return (null, null);
        }

        return (conversation, recipientUsername);
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        long messageId = 0,
        long conversationId = 0,
        Guid operationId = default,
        DateTimeOffset createdAt = default)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.PrivateResult,
            requestId,
            new Contracts.PrivateSendResult(
                success,
                errorCode,
                messageText,
                messageId,
                conversationId,
                operationId,
                createdAt)));
    }
}
