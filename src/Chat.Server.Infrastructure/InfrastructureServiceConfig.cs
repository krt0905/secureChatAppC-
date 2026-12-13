using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Groups;
using Chat.Server.Core.Profiles;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Chat.Server.Infrastructure;

/// <summary>
/// Composition-root helpers for the EF Core infrastructure layer.
/// Replaces the Npgsql repository registrations without changing
/// the <see cref="IAccountRepository"/>/<see cref="IMessageRepository"/>
/// contracts consumed by handlers.
/// </summary>
public static class InfrastructureServiceConfig
{
    /// <summary>
    /// Registers a pooled <see cref="ChatDbContext"/> factory and the
    /// EF Core repository implementations. Call instead of registering
    /// <see cref="AccountRepository"/>/<see cref="MessageRepository"/> directly.
    /// </summary>
    public static IServiceCollection AddEfInfrastructure(
        this IServiceCollection services,
        string dbConnectionString)
    {
        services.AddPooledDbContextFactory<ChatDbContext>(options =>
            options.UseNpgsql(dbConnectionString));

        services.AddSingleton<IAccountRepository, EfAccountRepository>();
        services.AddSingleton<IMessageRepository, EfMessageRepository>();
        services.AddSingleton<IUserProfileRepository, EfUserProfileRepository>();

        // M6-T3 Phase C: the message repository re-checks the
        // bidirectional block state INSIDE the PRIVATE persist
        // transaction (block-vs-commit race closure). The friend
        // repository is shared — same aggregate (blocked_users).
        services.AddSingleton<EfMessageRepository.BlockChecker>(sp =>
        {
            Core.Friends.IFriendRepository friends =
                sp.GetRequiredService<Core.Friends.IFriendRepository>();
            return friends.IsBlockedAsync;
        });

        // M4-T2: friend-request persistence (friend_requests /
        // friendships tables from the M2-T3 schema).
        services.AddSingleton<IFriendRepository, EfFriendRepository>();

        // M4-T5: private-conversation persistence (conversations /
        // conversation_members tables from the M2-T2 schema).
        services.AddSingleton<IConversationRepository, EfConversationRepository>();

        // M5-T1: group-creation persistence (same conversations /
        // conversation_members tables; atomic conversation + creator
        // ADMIN membership transaction).
        services.AddSingleton<IGroupRepository, EfGroupRepository>();

        // M5-T2: group-invitation persistence (group_join_requests
        // table from the M2-T4 schema; UX_group_join_requests_active
        // enforces one active invitation per (conversation, target)).
        services.AddSingleton<IGroupInvitationRepository, EfGroupRepository>();

        return services;
    }
}
