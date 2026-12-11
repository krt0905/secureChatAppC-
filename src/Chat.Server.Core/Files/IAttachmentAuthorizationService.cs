namespace Chat.Server.Core.Files;

/// <summary>Outcome of an attachment authorization check (M6-T2d-1).
/// Used at BOTH authorization points: token issuance and the
/// transfer-start recheck.</summary>
public enum AttachmentAuthorizationStatus
{
    /// <summary>The caller is authorized for this conversation.</summary>
    Allowed,

    /// <summary>Authentication/account resolution failed.</summary>
    Unauthorized,

    /// <summary>The conversation does not exist, is of the wrong type,
    /// or is soft-deleted (one generic code — no enumeration).</summary>
    ConversationNotFound,

    /// <summary>The caller has no ACTIVE membership (groups) or is not
    /// an active participant (private).</summary>
    NotMember,

    /// <summary>The requested attachment message does not exist, is
    /// soft-deleted, or carries no attachment row (download only).</summary>
    AttachmentNotFound,

    /// <summary>A bidirectional block exists between the caller and
    /// the other PRIVATE participant.</summary>
    Blocked,

    /// <summary>Transient storage failure — the caller may retry.</summary>
    Unavailable
}

/// <summary>
/// Attachment authorization contract (M6-T2d-1). Enforces the
/// conversation-level rules for PRIVATE and GROUP attachment transfers
/// at token issuance AND at transfer start (the recheck).
///
/// PRIVATE upload/download rules:
/// - the conversation must exist, be PRIVATE and not soft-deleted;
/// - the caller must be an active participant;
/// - blocking is BIDIRECTIONAL (either direction rejects);
/// - friendship is NOT required.
///
/// GROUP upload/download rules:
/// - the group must exist and not be soft-deleted;
/// - the caller must have an ACTIVE membership (left_at IS NULL);
/// - ADMIN and MEMBER are both allowed; former members are rejected;
/// - blocking does not remove members from shared groups.
///
/// GROUP download additionally resolves the ACTIVE membership's
/// history_access_from boundary (M5-T3-D02): share_all_history=true →
/// group.created_at; false → the latest interval's joined_at; a null
/// boundary (creator membership) grants full history. Previous
/// membership intervals never grant access.
/// </summary>
public interface IAttachmentAuthorizationService
{
    /// <summary>
    /// Authorizes an attachment UPLOAD into the given conversation.
    /// </summary>
    Task<AttachmentAuthorizationStatus> AuthorizeUploadAsync(
        string callerUsername,
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Authorizes an attachment DOWNLOAD of the given message's
    /// attachment. Enforces conversation membership, the message's
    /// existence/soft-delete state and — for GROUP conversations — the
    /// history_access_from boundary against the message's created_at.
    /// Returns the server-resolved storage name via
    /// <paramref name="storageName"/> (never client input).
    /// </summary>
    Task<(AttachmentAuthorizationStatus Status, string? StorageName)>
        AuthorizeDownloadAsync(
            string callerUsername,
            long messageId,
            CancellationToken cancellationToken = default);
}
