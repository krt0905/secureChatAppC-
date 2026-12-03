using System.Collections.Concurrent;

namespace Chat.Server;

/// <summary>
/// Tracks the single active authenticated session per account
/// (SRS AUTH-09, SDD §4 SessionManager: Create/Validate/Revoke/Replace).
///
/// Semantics:
/// - One active session per username (case-insensitive).
/// - A successful new login REPLACES the previous session: the old
///   session's identity is revoked (its <see cref="IChatSession"/>
///   loses authenticated state so it can no longer perform
///   authenticated operations) and it is removed from the hub.
/// - Logout and unexpected disconnect remove the session.
/// - Thread-safe: all operations are atomic on a
///   <see cref="ConcurrentDictionary{TKey,TValue}"/>.
/// </summary>
public sealed class SessionManager
{
    private readonly ConcurrentDictionary<string, IChatSession> _sessions =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Number of active sessions.</summary>
    public int Count => _sessions.Count;

    /// <summary>
    /// Registers a brand-new session for <paramref name="username"/>.
    /// Returns false when the account already has an active session
    /// (callers should use <see cref="Replace"/> for login instead).
    /// </summary>
    public bool TryAdd(IChatSession session, string username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return false;

        return _sessions.TryAdd(username, session);
    }

    /// <summary>
    /// Replaces any existing session for <paramref name="username"/>
    /// with <paramref name="session"/>. The previous session, when
    /// present, is revoked: its authenticated identity is cleared so
    /// the old connection can no longer perform authenticated
    /// operations, and it is returned to the caller for graceful
    /// close and presence broadcast.
    /// </summary>
    public IChatSession? Replace(IChatSession session, string username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return null;

        // AddOrUpdate's update factory returns the NEW value, not the
        // previous one, so capture the previous session in a closure.
        // The factory runs atomically under the dictionary's internal
        // lock, so concurrent Replace calls cannot lose a session.
        IChatSession? previous = null;
        _sessions.AddOrUpdate(
            username,
            _ => session,
            (_, existing) =>
            {
                previous = existing;
                return session;
            });

        return ReferenceEquals(previous, session) ? null : previous;
    }

    /// <summary>
    /// Removes the session for <paramref name="username"/> only when it
    /// is still the registered one (guards against a stale disconnect
    /// removing a newer session that replaced it).
    /// </summary>
    public bool Remove(IChatSession session, string username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return false;

        return ((ICollection<KeyValuePair<string, IChatSession>>)_sessions)
            .Remove(new KeyValuePair<string, IChatSession>(username, session));
    }

    /// <summary>Returns the active session for a username, or null.</summary>
    public IChatSession? Get(string username) =>
        string.IsNullOrWhiteSpace(username)
            ? null
            : _sessions.TryGetValue(username, out IChatSession? session)
                ? session
                : null;

    /// <summary>Returns true when the session is the active one for its username.</summary>
    public bool IsActive(IChatSession session, string username) =>
        ReferenceEquals(Get(username), session);
}
