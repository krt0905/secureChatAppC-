using Chat.Server;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M3-T2 Part B: unit tests for the server-side login rate limiter.
/// Pure in-memory with an injectable clock — no PostgreSQL, no sockets,
/// no real waiting. Policy under test:
/// - 5 failed logins / 15-minute rolling window → 15-minute lockout.
/// - Third lockout escalates to 24 hours.
/// - Successful login clears the failed-attempt counter.
/// - No permanent lockout.
/// </summary>
public sealed class LoginRateLimiterTests
{
    private static readonly DateTimeOffset Start =
        new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private static LoginRateLimiter CreateLimiter(
        FakeClock clock) => new(() => clock.Now);

    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = Start;

        public void Advance(TimeSpan by) => Now += by;
    }

    private static void Fail(LoginRateLimiter limiter, string user, int times)
    {
        for (int i = 0; i < times; i++)
            limiter.RecordFailure(user);
    }

    // ------------------------------------------------------------------
    // Threshold and window
    // ------------------------------------------------------------------

    [Fact]
    public void BelowThreshold_NotLockedOut()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts - 1);

        Assert.False(limiter.IsLockedOut("alice"));
    }

    [Fact]
    public void ReachingThreshold_LocksFor15Minutes()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);

        Assert.Equal(
            LoginRateLimiter.LockoutDuration,
            limiter.GetRemainingLock("alice"));
    }

    [Fact]
    public void WindowExpiration_ClearsOldFailures()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        // 4 failures, then the window expires before the 5th.
        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts - 1);
        clock.Advance(LoginRateLimiter.FailureWindow + TimeSpan.FromMinutes(1));

        limiter.RecordFailure("alice");

        Assert.False(limiter.IsLockedOut("alice"));
    }

    [Fact]
    public void FailuresOutsideWindow_DoNotAccumulate()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        // 4 failures, window expires, 4 more failures — still below the
        // threshold because only in-window failures count.
        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts - 1);
        clock.Advance(LoginRateLimiter.FailureWindow + TimeSpan.FromMinutes(1));
        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts - 1);

        Assert.False(limiter.IsLockedOut("alice"));
    }

    [Fact]
    public void LockoutExpires_After15Minutes()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);
        clock.Advance(LoginRateLimiter.LockoutDuration);

        Assert.False(limiter.IsLockedOut("alice"));
    }

    // ------------------------------------------------------------------
    // Escalation
    // ------------------------------------------------------------------

    [Fact]
    public void ThirdLockout_EscalatesTo24Hours()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        // Lockout 1 and 2: 15 minutes each, separated by window expiry.
        for (int round = 0; round < 2; round++)
        {
            Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);
            clock.Advance(LoginRateLimiter.LockoutDuration + TimeSpan.FromMinutes(1));
            clock.Advance(LoginRateLimiter.FailureWindow);
        }

        // Lockout 3: escalates to a day.
        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);

        Assert.Equal(
            LoginRateLimiter.ExtendedLockoutDuration,
            limiter.GetRemainingLock("alice"));
    }

    [Fact]
    public void FourthLockout_StillTemporary_24Hours()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        // Lockouts 1 and 2 (15 min each), then lockout 3 (24 h).
        for (int round = 0; round < 2; round++)
        {
            Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);
            clock.Advance(LoginRateLimiter.LockoutDuration + TimeSpan.FromMinutes(1));
            clock.Advance(LoginRateLimiter.FailureWindow);
        }

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);
        Assert.Equal(
            LoginRateLimiter.ExtendedLockoutDuration,
            limiter.GetRemainingLock("alice"));

        // Wait out the 24-hour lock, then trigger the fourth lockout.
        clock.Advance(LoginRateLimiter.ExtendedLockoutDuration + TimeSpan.FromMinutes(1));
        clock.Advance(LoginRateLimiter.FailureWindow);

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);

        // No permanent lockout: still a bounded 24-hour lock.
        Assert.Equal(
            LoginRateLimiter.ExtendedLockoutDuration,
            limiter.GetRemainingLock("alice"));
        clock.Advance(LoginRateLimiter.ExtendedLockoutDuration);
        Assert.False(limiter.IsLockedOut("alice"));
    }

    // ------------------------------------------------------------------
    // Success clears the counter
    // ------------------------------------------------------------------

    [Fact]
    public void SuccessfulLogin_ClearsFailureCounter()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts - 1);
        limiter.RecordSuccess("alice");

        // Counter cleared: a full new run of failures is needed.
        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts - 1);
        Assert.False(limiter.IsLockedOut("alice"));

        limiter.RecordFailure("alice");
        Assert.True(limiter.IsLockedOut("alice"));
    }

    [Fact]
    public void Success_DoesNotLiftActiveLock()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);
        limiter.RecordSuccess("alice");

        Assert.True(limiter.IsLockedOut("alice"));
    }

    // ------------------------------------------------------------------
    // Username handling / no enumeration
    // ------------------------------------------------------------------

    [Fact]
    public void UnknownUsername_IsLimitedTheSameWay()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        // The limiter has no notion of account existence: an unknown
        // username hits the same threshold as a real one.
        Fail(limiter, "ghost", LoginRateLimiter.MaxFailedAttempts);

        Assert.True(limiter.IsLockedOut("ghost"));
    }

    [Fact]
    public void Username_IsCaseInsensitive()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "Alice", LoginRateLimiter.MaxFailedAttempts - 1);

        limiter.RecordFailure("ALICE");

        Assert.True(limiter.IsLockedOut("alice"));
    }

    [Fact]
    public void Username_IsTrimmed()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "  alice  ", LoginRateLimiter.MaxFailedAttempts);

        Assert.True(limiter.IsLockedOut("alice"));
    }

    [Fact]
    public void EmptyUsername_IsIgnored()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        limiter.RecordFailure("");
        limiter.RecordFailure("   ");
        limiter.RecordSuccess("");

        Assert.False(limiter.IsLockedOut(""));
        Assert.Null(limiter.GetRemainingLock(""));
    }

    [Fact]
    public void IndependentAccounts_DoNotAffectEachOther()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);

        Assert.True(limiter.IsLockedOut("alice"));
        Assert.False(limiter.IsLockedOut("bob"));
    }

    // ------------------------------------------------------------------
    // Thread safety
    // ------------------------------------------------------------------

    [Fact]
    public void ConcurrentFailures_LockExactlyAtThreshold()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);
        const int contenders = LoginRateLimiter.MaxFailedAttempts * 4;

        Parallel.For(0, contenders, _ => limiter.RecordFailure("alice"));

        // Locked, and the lockout count is exactly 1 — no double counting.
        Assert.True(limiter.IsLockedOut("alice"));
        Assert.Equal(
            LoginRateLimiter.LockoutDuration,
            limiter.GetRemainingLock("alice"));
    }

    [Fact]
    public void ConcurrentSuccessAndFailure_NeverThrows()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Parallel.For(0, 64, i =>
        {
            if (i % 2 == 0)
                limiter.RecordFailure("alice");
            else
                limiter.RecordSuccess("alice");
        });

        // Any stable outcome is acceptable; the contract is that the
        // concurrent updates are atomic and leave a consistent state.
        var remaining = limiter.GetRemainingLock("alice");
        Assert.True(remaining is null || remaining > TimeSpan.Zero);
    }
}
