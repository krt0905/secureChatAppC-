using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Files;
using Chat.Server.FileTransfer;
using Chat.Server.Handlers;
using Chat.Server.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Chat.Server;

/// <summary>
/// Composition root for the server. Builds the DI container with
/// repositories, services, hub and protocol message handlers.
/// </summary>
public static class ServerServiceConfig
{
    /// <summary>Port of the dedicated file-transfer TLS listener.</summary>
    public const int FileTransferPort = 5001;

    public static IServiceCollection AddServerServices(
        this IServiceCollection services,
        string dbConnectionString)
    {
        services.AddLogging(builder =>
        {
            builder.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.TimestampFormat = "HH:mm:ss ";
            });
            builder.SetMinimumLevel(LogLevel.Information);
        });

        // Infrastructure (EF Core — M2-T1; replaces direct Npgsql
        // repositories behind the same IAccountRepository/
        // IMessageRepository contracts).
        services.AddEfInfrastructure(dbConnectionString);

        // Domain services
        services.AddSingleton<PasswordHasher>();
        services.AddSingleton<AuthenticationService>();
        services.AddSingleton<SessionManager>();
        services.AddSingleton<ChatHub>();
        services.AddSingleton<LoginRateLimiter>();

        // M5-T6: per-group delivery gate (corrected Approach A).
        // Singleton — the gates must be process-wide so a send's
        // delivery pass and a revocation's commit serialize on the
        // same semaphore for one conversation.
        services.AddSingleton<IGroupDeliveryCoordinator,
            GroupDeliveryCoordinator>();

        // Protocol handlers (each maps one message type)
        services.AddSingleton<AuthMessageHandler>();
        services.AddSingleton<RegisterMessageHandler>();
        services.AddSingleton<LogoutMessageHandler>();
        services.AddSingleton<ChatMessageHandler>();
        services.AddSingleton<HistoryMessageHandler>();
        services.AddSingleton<UserProfileMessageHandler>();
        // M3-T3 final verification bug fix: the dispatcher maps one
        // message type per handler, so users.update_profile needs its
        // own registration or the envelope is silently dropped.
        services.AddSingleton<UserProfileUpdateMessageHandler>();

        // M4-T1: dedicated handler for users.search (one message type
        // per handler — same dispatcher rule as above).
        services.AddSingleton<UserSearchMessageHandler>();

        // M4-T2: friend-request handlers (one message type each —
        // friends.request, friends.list_incoming, friends.respond).
        // Round 6 issue 2: friends.list_outgoing (pending SENT list).
        services.AddSingleton<FriendRequestMessageHandler>();
        services.AddSingleton<FriendListIncomingMessageHandler>();
        services.AddSingleton<FriendListOutgoingMessageHandler>();
        services.AddSingleton<FriendRespondMessageHandler>();

        // M4-T3: friend list & remove (one message type each —
        // friends.list, friends.remove).
        services.AddSingleton<FriendListMessageHandler>();
        services.AddSingleton<FriendRemoveMessageHandler>();

        // M4-T4: blocking & unblocking (one message type each —
        // blocks.add, blocks.remove, blocks.list).
        services.AddSingleton<BlockUserMessageHandler>();
        services.AddSingleton<UnblockUserMessageHandler>();
        services.AddSingleton<BlockedListMessageHandler>();

        // M4-T5: private messaging (one message type each —
        // private.send, private.history_get).
        services.AddSingleton<PrivateMessageHandler>();
        services.AddSingleton<PrivateHistoryHandler>();

        // M6-T3: read cursors & unread counts (one message type each —
        // private.mark_read, private.unread_count_get).
        services.AddSingleton<MarkReadHandler>();
        services.AddSingleton<UnreadCountHandler>();

        // M7-01: message reactions (one message type —
        // messages.reaction_set; the reaction_updated push is sent
        // from the same handler after the commit).
        services.AddSingleton<ReactionMessageHandler>();
        services.AddSingleton<MessagesDeleteHandler>();

        // M4-T6: conversation list (one message type —
        // conversations.list).
        services.AddSingleton<ConversationsListHandler>();

        // M5-T1: group creation (one message type — groups.create).
        services.AddSingleton<GroupsCreateHandler>();

        // Round 3 UI: per-user conversation hiding (one message type —
        // conversations.hide).
        services.AddSingleton<ConversationsHideHandler>();

        // Round 3 UI: active group listing for the sidebar (one message
        // type — groups.list).
        services.AddSingleton<GroupsListHandler>();

        // Round 4 UI: DIRECT member addition (one message type —
        // groups.add_member). No invitation/approval; the caller must
        // be an ACTIVE member and the target becomes MEMBER at once.
        services.AddSingleton<GroupsAddMemberHandler>();

        // Round 4 UI: ACTIVE member listing for the View Members
        // window (one message type — groups.members). Only an ACTIVE
        // member of the group may list; public data only.
        services.AddSingleton<GroupsMembersHandler>();

        // M5-T2: group invitations (one message type each —
        // groups.invite, groups.list_invitations,
        // groups.respond_invitation).
        services.AddSingleton<GroupInviteHandler>();
        services.AddSingleton<GroupListInvitationsHandler>();
        services.AddSingleton<GroupRespondInvitationHandler>();

        // M5-T3: admin approval & membership (one message type each —
        // groups.list_approvals, groups.review_invitation).
        services.AddSingleton<GroupListApprovalsHandler>();
        services.AddSingleton<GroupReviewInvitationHandler>();

        // M5-T4: group messaging (one message type — groups.send).
        services.AddSingleton<GroupSendMessageHandler>();

        // M5-T5: group history (one message type — groups.history_get).
        services.AddSingleton<GroupHistoryHandler>();

        // M5-T6: group management & membership revocation (one message
        // type each — groups.leave, groups.remove_member,
        // groups.set_role, groups.delete). Single-ADMIN ownership
        // model: groups.set_role is disabled (unsupported_operation);
        // ownership changes via groups.transfer_admin.
        services.AddSingleton<GroupLeaveHandler>();
        services.AddSingleton<GroupRemoveMemberHandler>();
        services.AddSingleton<GroupSetRoleHandler>();
        services.AddSingleton<GroupDeleteHandler>();

        // Single-ADMIN ownership model: explicit ownership transfer
        // (one message type — groups.transfer_admin).
        services.AddSingleton<GroupsTransferAdminHandler>();

        // Approved ban decision: the sole ADMIN bans/unbans users from
        // a specific group (one message type each — groups.ban,
        // groups.unban, groups.list_bans).
        services.AddSingleton<GroupBanHandler>();
        services.AddSingleton<GroupUnbanHandler>();
        services.AddSingleton<GroupsListBansHandler>();

        // M6-T3 (O3): post-commit push events for group-management
        // operations. Singleton — stateless over the repositories and
        // the session manager; shared by all management handlers.
        services.AddSingleton<GroupEventPublisher>();

        // M3-T4: avatar file transfer. The token service and storage
        // are singletons so issued tickets and stored files outlive
        // individual connections. M3-T4.1: the advertised transfer
        // endpoint comes from the environment (CHATAPP_TRANSFER_HOST /
        // CHATAPP_TRANSFER_PORT); no hardcoded host advertisement.
        services.AddSingleton(FileTransferEndpointOptions.FromEnvironment());
        services.AddSingleton<IFileTransferTokenService, FileTransferTokenService>();
        services.AddSingleton<IFileStorage, FileSystemAvatarStorage>();

        // M6-T2c: streaming attachment storage (bounded-memory
        // transport). Singleton so staged/promoted files outlive
        // individual connections.
        services.AddSingleton<IAttachmentStorage, FileSystemAttachmentStorage>();

        // M6-T2d-1: attachment authorization (conversation-level rules
        // for PRIVATE and GROUP transfers). Singleton — stateless over
        // repositories; every call reads FRESH server state, so it
        // serves both authorization points (issuance + transfer-start
        // recheck) without caching.
        services.AddSingleton<IAttachmentAuthorizationService,
            AttachmentAuthorizationService>();

        // M6-T2d-2: the attachment transfer server now persists the
        // message + attachment metadata atomically after promotion and
        // delivers the push events. All persistence/delivery
        // dependencies resolve from the same container.
        services.AddSingleton<AttachmentTransferServer>();

        // M6 review finding 2: startup-only orphan reconciliation for
        // promoted files without committed metadata (fail closed on
        // database unavailability; no periodic cleanup).
        services.AddSingleton<AttachmentOrphanReconciler>();

        services.AddSingleton<AvatarUploadTokenMessageHandler>();
        services.AddSingleton<AvatarDownloadTokenMessageHandler>();

        // M6-T2d-1: claim-bound attachment token handlers (one message
        // type each — file.upload_token, file.download_token).
        services.AddSingleton<FileUploadTokenMessageHandler>();
        services.AddSingleton<FileDownloadTokenMessageHandler>();

        services.AddSingleton<FileTransferServer>();

        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<AuthMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<RegisterMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<LogoutMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<ChatMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<HistoryMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UserProfileMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UserProfileUpdateMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UserSearchMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendRequestMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendListIncomingMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendListOutgoingMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendRespondMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendListMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendRemoveMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<BlockUserMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UnblockUserMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<BlockedListMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<PrivateMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<PrivateHistoryHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<MarkReadHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UnreadCountHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<ReactionMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<MessagesDeleteHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<ConversationsListHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsCreateHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<ConversationsHideHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsListHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsAddMemberHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsMembersHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupInviteHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupListInvitationsHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupRespondInvitationHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupListApprovalsHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupReviewInvitationHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupSendMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupHistoryHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupLeaveHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupRemoveMemberHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupSetRoleHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupDeleteHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsTransferAdminHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupBanHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupUnbanHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsListBansHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<AvatarUploadTokenMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<AvatarDownloadTokenMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FileUploadTokenMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FileDownloadTokenMessageHandler>());

        services.AddSingleton<MessageDispatcher>();

        return services;
    }
}
