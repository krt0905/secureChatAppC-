using Chat.Server;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M3-T2 Part B / M3-T2.1: unit tests for the server-side login rate
/// limiter. Pure in-memory with an injectable clock — no PostgreSQL, no
/// sockets, no real waiting. Policy under test:
/// - 5 failed logins / 15-minute rolling window → fixed 15-minute lockout.
/// - No escalation: repeated lockouts never extend the duration and
///   there is no permanent lockout.
/// - Successful login clears the failed-attempt counter.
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
    // Fixed lockout (M3-T2.1): no escalation, repeated lockouts
    // ------------------------------------------------------------------

    [Fact]
    public void RepeatedLockouts_AlwaysFixed15Minutes_NoEscalation()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        // Five consecutive lockout cycles: each must be exactly the
        // fixed 15-minute lock — never longer.
        for (int cycle = 0; cycle < 5; cycle++)
        {
            Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);

            Assert.Equal(
                LoginRateLimiter.LockoutDuration,
                limiter.GetRemainingLock("alice"));

            // Wait out the lock and let the failure window expire
            // before the next cycle.
            clock.Advance(LoginRateLimiter.LockoutDuration + TimeSpan.FromMinutes(1));
            clock.Advance(LoginRateLimiter.FailureWindow);
            Assert.False(limiter.IsLockedOut("alice"));
        }
    }

    [Fact]
    public void LockoutExpiration_CounterStartsFresh_SingleFailureDoesNotRelock()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);
        Assert.True(limiter.IsLockedOut("alice"));

        // Advance past the lockout. The failure list was cleared when the
        // lockout triggered, so the counter starts fresh.
        clock.Advance(LoginRateLimiter.LockoutDuration + TimeSpan.FromMinutes(1));
        Assert.False(limiter.IsLockedOut("alice"));

        // A single new failure must NOT re-lock.
        limiter.RecordFailure("alice");
        Assert.False(limiter.IsLockedOut("alice"));

        // A full new run of failures is required to lock again.
        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts - 1);
        Assert.True(limiter.IsLockedOut("alice"));
        Assert.Equal(
            LoginRateLimiter.LockoutDuration,
            limiter.GetRemainingLock("alice"));
    }

    [Fact]
    public void LockoutExpiration_AfterWindowExpires_RequiresFullNewRun()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);
        clock.Advance(LoginRateLimiter.LockoutDuration + TimeSpan.FromMinutes(1));
        clock.Advance(LoginRateLimiter.FailureWindow);

        Assert.False(limiter.IsLockedOut("alice"));

        // Window fully expired: a fresh run of failures is required.
        Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts - 1);
        Assert.False(limiter.IsLockedOut("alice"));

        limiter.RecordFailure("alice");
        Assert.True(limiter.IsLockedOut("alice"));
    }

    [Fact]
    public void NoEscalation_AfterManyLockouts_StillTemporary()
    {
        var clock = new FakeClock();
        var limiter = CreateLimiter(clock);

        // Ten lockout cycles: the lock duration must never grow and the
        // account must never become permanently locked.
        for (int cycle = 0; cycle < 10; cycle++)
        {
            Fail(limiter, "alice", LoginRateLimiter.MaxFailedAttempts);

            TimeSpan? remaining = limiter.GetRemainingLock("alice");
            Assert.NotNull(remaining);
            Assert.Equal(LoginRateLimiter.LockoutDuration, remaining);

            clock.Advance(LoginRateLimiter.LockoutDuration + TimeSpan.FromMinutes(1));
            clock.Advance(LoginRateLimiter.FailureWindow);
        }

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
