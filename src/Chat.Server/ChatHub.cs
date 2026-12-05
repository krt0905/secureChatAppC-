
using System.Collections.Concurrent;
using Chat.Protocol;

namespace Chat.Server;

/// <summary>
/// Tracks online sessions and broadcasts to all of them.
/// Join semantics follow AUTH-09: a new login for an account that is
/// already online REPLACES the old session (the caller revokes and
/// closes it) instead of rejecting the second login.
/// </summary>
public sealed class ChatHub
{
    private readonly ConcurrentDictionary<string, IChatSession> _sessions =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Joins <paramref name="session"/> as <paramref name="username"/>.
    /// When the account is already online, the previous session is
    /// returned so the caller can revoke it; the new session is
    /// registered either way.
    /// </summary>
    /// <remarks>
    /// ConcurrentDictionary.AddOrUpdate returns the NEW value, not the
    /// previous one, so the previous session must be captured in the
    /// update-factory closure (same pattern as SessionManager.Replace).
    /// The factory runs atomically under the dictionary's internal
    /// lock, so concurrent joins cannot lose a session.
    /// </remarks>
    public IChatSession? TryJoin(IChatSession session, string username)
    {
        IChatSession? previous = null;
        _sessions.AddOrUpdate(
            username,
            _ => session,
            (_, existing) =>
            {
                previous = existing;
                return session;
            });

        session.BindUsername(username);

        return ReferenceEquals(previous, session) ? null : previous;
    }

    public bool Leave(IChatSession session)
    {
        if (string.IsNullOrWhiteSpace(session.Username))
            return false;

        if (!_sessions.TryGetValue(session.Username, out var current))
            return false;

        if (!ReferenceEquals(current, session))
            return false;

        return _sessions.TryRemove(session.Username, out _);
    }

    public string[] GetOnlineUsers()
    {
        return _sessions.Keys
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void Broadcast(ChatMessage message)
    {
        foreach (IChatSession session in _sessions.Values)
        {
            if (!session.TrySend(message))
            {
                // Hàng đợi đầy: đóng kết nối để giải phóng tài nguyên.
                session.Dispose();
            }
        }
    }
}
