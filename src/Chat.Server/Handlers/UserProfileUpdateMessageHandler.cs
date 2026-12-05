using Chat.Protocol;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Dispatcher entry point for "users.update_profile" (M3-T3 final
/// verification bug fix).
///
/// <see cref="MessageDispatcher"/> maps exactly one message type per
/// handler, and <see cref="UserProfileMessageHandler"/> is registered
/// under "users.get_profile". Without this class the update envelope
/// had no handler, was silently dropped by the dispatcher, and the
/// client timed out waiting for users.profile_result.
///
/// This handler owns no business logic: it delegates to
/// <see cref="UserProfileMessageHandler.HandleAsync"/>, which already
/// branches on <see cref="MessageTypes.UsersUpdateProfile"/> and
/// contains the authorization, validation and persistence flow covered
/// by UserProfileHandlerTests.
/// </summary>
public class UserProfileUpdateMessageHandler : MessageHandlerBase
{
    private readonly UserProfileMessageHandler _profileHandler;

    public override string MessageType => MessageTypes.UsersUpdateProfile;

    public UserProfileUpdateMessageHandler(
        UserProfileMessageHandler profileHandler,
        ILogger<UserProfileUpdateMessageHandler> logger)
        : base(logger)
    {
        _profileHandler = profileHandler;
    }

    public override Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        // message.Type is UsersUpdateProfile, so the delegated handler
        // routes to its update branch (auth check, validation, save).
        return _profileHandler.HandleAsync(context, message);
    }
}
