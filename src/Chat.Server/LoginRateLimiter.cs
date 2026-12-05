using System.Collections.Concurrent;

namespace Chat.Server;

/// <summary>
/// Server-side login rate limiting (M3-T2, Part B).
///
/// Policy:
/// - At most <see cref="MaxFailedAttempts"/> failed logins per username
///   inside a rolling <see cref="FailureWindow"/> (15 minutes).
/// - Reaching the threshold temporarily rejects new login attempts for
///   <see cref="LockoutDuration"/> (15 minutes).
/// - The third lockout escalates to <see cref="ExtendedLockoutDuration"/>
///   (24 hours). All lockouts are temporary: there is no permanent
///   account lockout.
/// - A successful login clears the failed-attempt counter.
///
/// Design notes:
/// - Keyed by trimmed username, case-insensitively, for existing and
///   non-existing accounts alike so the limiter itself never reveals
///   whether a username exists (no user enumeration).
/// - Thread-safe: state lives in a
///   <see cref="ConcurrentDictionary{TKey,TValue}"/> whose values are
///   immutable records replaced atomically via AddOrUpdate (same
///   closure-capture pattern as SessionManager.Replace / ChatHub.TryJoin).
/// - Purely in-memory: counters reset when the server restarts. This is
///   a deliberate trade-off — no database schema change was authorized
///   for M3-T2.
/// </summary>
public sealed class LoginRateLimiter
{
    /// <summary>Failed logins allowed inside one rolling window.</summary>
    public const int MaxFailedAttempts = 5;

    /// <summary>Rolling window for counting failed attempts.</summary>
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    /// <summary>Lockout ordinal that escalates to a day lock.</summary>
    public const int LockoutsBeforeDayLock = 3;

    /// <summary>Duration of lockouts one and two.</summary>
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    /// <summary>Duration of the third and subsequent lockouts.</summary>
    public static readonly TimeSpan ExtendedLockoutDuration = TimeSpan.FromHours(24);

    private sealed record Entry(
        IReadOnlyList<DateTimeOffset> Failures,
        int LockoutCount,
        DateTimeOffset? LockedUntil);

    private readonly ConcurrentDictionary<string, Entry> _entries =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<DateTimeOffset> _utcNow;

    public LoginRateLimiter(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Returns the remaining lock time for the username, or null when
    /// the account is not currently locked.
    /// </summary>
    public TimeSpan? GetRemainingLock(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return null;

        DateTimeOffset now = _utcNow();

        if (!_entries.TryGetValue(username.Trim(), out Entry? entry))
            return null;

        if (entry.LockedUntil is DateTimeOffset until && until > now)
            return until - now;

        return null;
    }

    /// <summary>True when login attempts for this username are rejected.</summary>
    public bool IsLockedOut(string username) =>
        GetRemainingLock(username) is not null;

    /// <summary>
    /// Records a failed login attempt. When the rolling-window threshold
    /// is reached, the username is locked (15 min; 24 h from the third
    /// lockout on). Failures recorded while already locked are ignored
    /// so an attacker cannot extend an active lock.
    /// </summary>
    public void RecordFailure(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return;

        string key = username.Trim();
        DateTimeOffset now = _utcNow();

        _entries.AddOrUpdate(
            key,
            _ => new Entry(new[] { now }, 0, null),
            (_, existing) => ApplyFailure(existing, now));

        PruneIfIdle(key, now);
    }

    /// <summary>
    /// Records a successful login: clears the failed-attempt counter.
    /// An active lock is NOT lifted (a locked account cannot reach a
    /// successful login through the normal handler flow anyway).
    /// </summary>
    public void RecordSuccess(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return;

        string key = username.Trim();
        DateTimeOffset now = _utcNow();

        _entries.AddOrUpdate(
            key,
            _ => new Entry(Array.Empty<DateTimeOffset>(), 0, null),
            (_, existing) =>
                IsLocked(existing, now)
                    ? existing
                    : new Entry(Array.Empty<DateTimeOffset>(), existing.LockoutCount, null));

        PruneIfIdle(key, now);
    }

    private Entry ApplyFailure(Entry existing, DateTimeOffset now)
    {
        if (IsLocked(existing, now))
            return existing;

        // Rolling window: only failures inside the window count.
        List<DateTimeOffset> recent = existing.Failures
            .Where(failure => now - failure < FailureWindow)
            .ToList();
        recent.Add(now);

        if (recent.Count >= MaxFailedAttempts)
        {
            int lockoutCount = existing.LockoutCount + 1;
            TimeSpan duration = lockoutCount >= LockoutsBeforeDayLock
                ? ExtendedLockoutDuration
                : LockoutDuration;

            return new Entry(Array.Empty<DateTimeOffset>(), lockoutCount, now + duration);
        }

        return new Entry(recent, existing.LockoutCount, null);
    }

    private static bool IsLocked(Entry entry, DateTimeOffset now) =>
        entry.LockedUntil is DateTimeOffset until && until > now;

    private static bool IsIdle(Entry entry, DateTimeOffset now) =>
        !IsLocked(entry, now) &&
        !entry.Failures.Any(failure => now - failure < FailureWindow);

    /// <summary>
    /// Drops fully expired entries so a flood of bogus usernames cannot
    /// grow the dictionary without bound. Removal is guarded by
    /// reference equality, so a concurrent update is never lost.
    /// </summary>
    private void PruneIfIdle(string key, DateTimeOffset now)
    {
        if (_entries.TryGetValue(key, out Entry? entry) && IsIdle(entry, now))
        {
            ((ICollection<KeyValuePair<string, Entry>>)_entries)
                .Remove(new KeyValuePair<string, Entry>(key, entry));
        }
    }
}
