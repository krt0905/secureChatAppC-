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
    string Status,
    // Username privacy (P0): inviter display name resolved from
    // user_profiles (empty when the profile has none). Presentation
    // data only — identity/routing keeps using InviterUsername.
    string InviterDisplayName = "");

/// <summary>One pending admin approval (M5-T3). Public data
/// only — group name, invited username, inviter username and
/// creation time; never reviewer metadata or other groups'
/// queues.</summary>
public sealed record GroupApprovalSummary(
    long InvitationId,
    long ConversationId,
    string GroupName,
    string InvitedUsername,
    string InviterUsername,
    DateTimeOffset CreatedAtUtc,
    // Username privacy (P0): display names resolved from
    // user_profiles (empty when the profile has none). Presentation
    // data only — identity/routing keeps using the usernames.
    string InvitedDisplayName = "",
    string InviterDisplayName = "");

/// <summary>Outcome of an admin approve/reject attempt
/// (M5-T3). Only an ACTIVE ADMIN of the invitation's group may
/// review; only WAITING_APPROVAL → APPROVED (with atomic
/// membership creation) and WAITING_APPROVAL → REJECTED (no
/// membership) transitions exist.</summary>
public enum GroupApprovalStatus
{
    /// <summary>The review was applied. On approval the target's
    /// MEMBER membership was created in the same transaction.</summary>
    Success,

    /// <summary>The invitation id does not exist (no enumeration
    /// of other groups' queues).</summary>
    NotFound,

    /// <summary>The caller is not an ACTIVE ADMIN of the
    /// invitation's group (MEMBER, former member, or admin of a
    /// different group — one generic outcome).</summary>
    NotAdmin,

    /// <summary>The invitation is no longer WAITING_APPROVAL
    /// (invalid state transition).</summary>
    InvalidState,

    /// <summary>The group is no longer an active GROUP
    /// conversation (soft-deleted or retyped).</summary>
    GroupNotFound,

    /// <summary>The target is already an ACTIVE member.</summary>
    AlreadyMember,

    /// <summary>The group already has the maximum number of
    /// ACTIVE members (GroupRules.MaxMembers).</summary>
    GroupFull,

    /// <summary>Unexpected storage failure (rolled back).</summary>
    Failed
}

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

    /// <summary>
    /// Returns the WAITING_APPROVAL invitations of all groups where
    /// <paramref name="adminId"/> is an ACTIVE ADMIN (M5-T3, decision
    /// M5-T3-D01: an invitation remains valid even if its original
    /// inviter has left). Oldest first, public data only. Queues of
    /// groups the caller does not actively administer are never
    /// returned.
    /// </summary>
    Task<IReadOnlyList<GroupApprovalSummary>> ListPendingApprovalsAsync(
        long adminId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies an ACTIVE ADMIN's review to a WAITING_APPROVAL
    /// invitation (M5-T3): <paramref name="approve"/> moves it to
    /// APPROVED and creates the target's MEMBER membership in the
    /// SAME transaction (max <see cref="GroupRules.MaxMembers"/>
    /// active members enforced via a FOR UPDATE lock on the group
    /// row — the serialization point for all membership-mutating
    /// operations); otherwise to REJECTED with NO membership and
    /// share_all_history forced false. reviewed_by/reviewed_at are
    /// set from the admin id and server time. history_access_from
    /// on the new membership = group created_at when
    /// <paramref name="shareAllHistory"/> is true (decision
    /// M5-T3-D02), else the membership's joined_at. Rejoining users
    /// always get a NEW membership interval — old rows are never
    /// reactivated and grant no history rights.
    /// </summary>
    Task<GroupApprovalStatus> ReviewInvitationAsync(
        long invitationId,
        long adminId,
        bool approve,
        bool shareAllHistory,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the public data of one group-join request by id
    /// (M6-T3, O3): conversation id, group name and target username.
    /// Used by the review handler to address the post-commit
    /// member_added push event. Returns null when the invitation
    /// does not exist. Read-only, no authorization of its own — the
    /// caller (review handler) has already authorized the operation.
    /// </summary>
    Task<GroupInvitationDetail?> FindInvitationDetailAsync(
        long invitationId,
        CancellationToken cancellationToken = default);
}

/// <summary>Public data of one group-join request (M6-T3, O3) —
/// the minimum needed to address a member_added push event after
/// an approved invitation. No reviewer metadata.</summary>
public sealed record GroupInvitationDetail(
    long InvitationId,
    long ConversationId,
    string GroupName,
    string TargetUsername);
