using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "users.search" (M4-T1, P0 USER-04).
///
/// Authorization model: only authenticated connections may search;
/// unauthenticated connections receive "unauthorized" before any
/// data access.
///
/// Privacy model: results contain public data only (username,
/// display name, avatar reference). Password material, session data
/// and private settings are never projected. The requesting user is
/// always excluded from their own search results.
///
/// Validation: the query must contain 1-100 characters after
/// trimming (the same bound as the display-name column); an empty or
/// oversized query is rejected with "invalid_query" without touching
/// the database.
///
/// Dispatcher note (M3-T3 lesson): the dispatcher maps exactly one
/// message type per handler, so this is a dedicated handler for
/// "users.search" rather than a branch of
/// <see cref="UserProfileMessageHandler"/>; it is registered in BOTH
/// DI lists in ServerServiceConfig (concrete + IMessageHandler).
/// </summary>
public class UserSearchMessageHandler : MessageHandlerBase
{
    /// <summary>Maximum number of users returned per request.</summary>
    public const int MaxResults = 20;

    /// <summary>Maximum accepted query length after trimming.</summary>
    public const int MaxQueryLength = 100;

    private readonly IUserProfileRepository _profiles;

    public override string MessageType => MessageTypes.UsersSearch;

    public UserSearchMessageHandler(
        IUserProfileRepository profiles,
        ILogger<UserSearchMessageHandler> logger)
        : base(logger)
    {
        _profiles = profiles;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        // Server-side authorization: search requires an authenticated
        // connection.
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendSearchResult(
                context, message.RequestId,
                false, "unauthorized",
                "Authentication required.",
                []);
            return;
        }

        if (!TryGetPayload<Contracts.UsersSearch>(
                message, out var request,
                nameof(Contracts.UsersSearch.Query)) ||
            request!.Query is null)
        {
            SendSearchResult(
                context, message.RequestId,
                false, "invalid_query",
                "Search query is required.",
                []);
            return;
        }

        string query = request.Query.Trim();

        if (query.Length is < 1 or > MaxQueryLength)
        {
            SendSearchResult(
                context, message.RequestId,
                false, "invalid_query",
                $"Search query must contain 1 to {MaxQueryLength} characters.",
                []);
            return;
        }

        IReadOnlyList<UserProfileRecord> matches;

        try
        {
            matches = await _profiles.SearchAsync(
                query,
                context.AuthenticatedUsername!,
                MaxResults,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "User search failed for {Username} (query: {Query}).",
                context.AuthenticatedUsername, query);

            SendSearchResult(
                context, message.RequestId,
                false, "unavailable",
                "Could not perform the search. Please try again.",
                []);
            return;
        }

        Logger.LogInformation(
            "User {Username} searched '{Query}': {Count} result(s).",
            context.AuthenticatedUsername, query, matches.Count);

        SendSearchResult(
            context, message.RequestId,
            true, "ok", "Search completed.",
            matches
                .Select(p => new Contracts.UsersSearchItem(
                    p.Username, p.DisplayName, p.AvatarPath))
                .ToList());
    }

    private void SendSearchResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        List<Contracts.UsersSearchItem> users)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.UsersSearchResult,
            requestId,
            new Contracts.UsersSearchResult(
                success, errorCode, messageText, users)));
    }
}
