namespace Chat.Server.Core.Groups;

/// <summary>Outcome of a group-invitation send attempt (M5-T2,
/// P0 GROUP-01 workflow, SDD §6 GroupService.InviteUserAsync).</summary>
public enum GroupInviteStatus
{
    /// <summary>The invitation was stored as INVITED.</summary>
    Created,

    /// <summary>The conversation does not exist, is PRIVATE, or is
    /// soft-deleted (no enumeration of other groups).</summary>
    GroupNotFound,

    /// <summary>The inviter is not an ACTIVE member of the group
    /// (covers former members with left_at != NULL).</summary>
    NotMember,

    /// <summary>The invited account does not exist.</summary>
    TargetNotFound,

    /// <summary>The inviter addressed themselves (compared by
    /// resolved account ids, never by username strings).</summary>
    SelfInvite,

    /// <summary>The target is already an ACTIVE member of the group
    /// (a past membership with left_at != NULL does not count).</summary>
    AlreadyMember,

    /// <summary>An active invitation (INVITED or WAITING_APPROVAL)
    /// already exists for the same (conversation, target) — enforced
    /// by UX_group_join_requests_active, including the concurrent
    /// unique-index race.</summary>
    DuplicateInvitation,

    /// <summary>Unexpected storage failure (rolled back).</summary>
    Failed
}

/// <summary>Outcome of an invitation accept/decline attempt
/// (M5-T2). Only the invited target may respond; only the
/// INVITED → WAITING_APPROVAL and INVITED → DECLINED transitions
/// exist in M5-T2.</summary>
public enum GroupInvitationRespondStatus
{
    /// <summary>The transition was applied (invitation no longer
    /// INVITED; the row is preserved as history).</summary>
    Success,

    /// <summary>The invitation id does not exist or is not addressed
    /// to the caller (no enumeration of other users' invitations).</summary>
    NotFound,

    /// <summary>The invitation is no longer INVITED (invalid state
    /// transition — DECLINED/WAITING_APPROVAL/APPROVED/REJECTED/
    /// CANCELLED rows can never be answered again).</summary>
    InvalidState,

    /// <summary>The group is no longer an active GROUP conversation
    /// (soft-deleted or retyped) — the invitation cannot advance.</summary>
    GroupNotFound,

    /// <summary>Unexpected storage failure (rolled back).</summary>
    Failed
}

/// <summary>One incoming group invitation (M5-T2). Public data
/// only — group name, inviter username and creation time; never
/// reviewer metadata, settings or other users' invitations.</summary>
public sealed record GroupInvitationSummary(
    long InvitationId,
    long ConversationId,
    string GroupName,
    string InviterUsername,
    DateTimeOffset CreatedAtUtc,
    string Status);

/// <summary>
/// Group-invitation persistence contract (M5-T2, P0 GROUP-01
/// workflow). Implemented by <c>EfGroupRepository</c>
/// (Chat.Server.Infrastructure). Operates on the existing
/// group_join_requests table (M2-T4 schema) — no schema changes.
///
/// State machine (M5-T2 scope only):
///   INVITED → WAITING_APPROVAL  (target accepts; admin review is
///                                M5-T3)
///   INVITED → DECLINED          (target declines)
/// Terminal rows (DECLINED, APPROVED, REJECTED, CANCELLED) are
/// preserved as history and can never transition again.
///
/// Concurrency (M5-T2.1): at most one ACTIVE invitation per
/// (conversation, target) is enforced by the partial unique index
/// UX_group_join_requests_active — the database is the final
/// consistency boundary; the unique-violation race maps to
/// DuplicateInvitation. Responses validate the invitation, the
/// caller and the group state, then apply a conditional UPDATE
/// guarded on status = 'INVITED' — all inside ONE explicit database
/// transaction, so a failed response never leaves partially updated
/// state (no best-effort compensation after a commit). Exactly one
/// of two contradictory responses can win the row-level UPDATE race.
/// </summary>
public interface IGroupInvitationRepository
{
    /// <summary>
    /// Stores an INVITED group-join request from
    /// <paramref name="inviterId"/> for
    /// <paramref name="targetId"/> in the given conversation after
    /// checking the business rules (active GROUP, inviter is an
    /// active member, target exists, no self-invite, target not an
    /// active member, no active invitation). Direction is preserved:
    /// requested_by = inviter, target_user_id = target — never
    /// reordered.
    /// </summary>
    Task<GroupInviteStatus> InviteUserAsync(
        long conversationId,
        long inviterId,
        long targetId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the ACTIVE invitations (status INVITED) addressed to
    /// <paramref name="targetId"/>, oldest first, with public group
    /// and inviter data only. Terminal rows are NOT returned (they
    /// remain in the database as history).
    /// </summary>
    Task<IReadOnlyList<GroupInvitationSummary>> ListIncomingInvitationsAsync(
        long targetId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies the target's response to an INVITED invitation:
    /// <paramref name="accept"/> moves it to WAITING_APPROVAL,
    /// otherwise to DECLINED. responded_at is set from server time;
    /// reviewed_by/reviewed_at stay NULL (admin review is M5-T3);
    /// NO membership row is created. Only the invitation addressed
    /// to <paramref name="targetId"/> may be responded to, and only
    /// while its status is INVITED. The validation (invitation,
    /// caller, live GROUP) and the conditional UPDATE run inside one
    /// explicit transaction: on any failure nothing is written and
    /// the invitation keeps its previous state (M5-T2.1).
    /// </summary>
    Task<GroupInvitationRespondStatus> RespondToInvitationAsync(
        long invitationId,
        long targetId,
        bool accept,
        CancellationToken cancellationToken = default);
}
