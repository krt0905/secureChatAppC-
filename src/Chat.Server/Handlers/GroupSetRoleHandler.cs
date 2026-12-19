using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.set_role" (M5-T6, P0 GROUP-04) — DISABLED under
/// the approved single-ADMIN ownership model.
///
/// Ad-hoc promote/demote allowed any ACTIVE ADMIN to create up to 3
/// ADMINs (O2/O7), which conflicts with the final approved rules
/// (RULE 1: exactly ONE ACTIVE ADMIN; RULE 4/5: MEMBERs never change
/// roles; RULE 7/8: ownership changes ONLY via an explicit atomic
/// transfer). To guarantee no protocol path can create a second
/// ADMIN, EVERY groups.set_role request is now rejected with
/// unsupported_operation — before any authorization or database
/// work. Ownership changes exclusively via groups.transfer_admin
/// (GroupsTransferAdminHandler).
///
/// The handler stays registered so legacy clients receive a clean,
/// correlated error instead of an unknown-message timeout.
/// </summary>
public class GroupSetRoleHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsSetRole;

    public GroupSetRoleHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        GroupEventPublisher events,
        ILogger<GroupSetRoleHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _accounts = accounts;
        _events = events;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        // Single-ADMIN ownership model: the ad-hoc role-change
        // operation is unsupported. Rejected unconditionally — the
        // caller's role is irrelevant because NO caller may promote
        // or demote anyone anymore.
        SendResult(context, message.RequestId,
            false, Contracts.GroupManagementStatus.UnsupportedOperation,
            "Direct role changes are no longer supported. The group " +
            "admin can transfer ownership instead.");

        await Task.CompletedTask;
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsManagementResult,
            requestId,
            new Contracts.GroupManagementResult(
                success, errorCode, messageText)));
    }
}
