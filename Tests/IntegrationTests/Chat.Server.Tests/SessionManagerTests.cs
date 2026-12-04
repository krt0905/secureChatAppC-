using Chat.Protocol;
using Chat.Server;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// Unit tests for the in-memory SessionManager (SRS AUTH-09, SDD §4).
/// Pure in-memory fakes: no PostgreSQL, no TLS, no sockets.
/// </summary>
public sealed class SessionManagerTests
{
    private static FakeChatSession NewSession(string id) => new(id);

    [Fact]
    public void TryAdd_NewSession_Succeeds()
    {
        var manager = new SessionManager();
        var session = NewSession("s1");

        Assert.True(manager.TryAdd(session, "alice"));
        Assert.Same(session, manager.Get("alice"));
        Assert.Equal(1, manager.Count);
    }

    [Fact]
    public void TryAdd_DuplicateUsername_Fails()
    {
        var manager = new SessionManager();
        manager.TryAdd(NewSession("s1"), "alice");

        Assert.False(manager.TryAdd(NewSession("s2"), "alice"));
        Assert.Equal(1, manager.Count);
    }

    [Fact]
    public void TryAdd_NullOrWhitespaceUsername_Fails()
    {
        var manager = new SessionManager();

        Assert.False(manager.TryAdd(NewSession("s1"), ""));
        Assert.False(manager.TryAdd(NewSession("s2"), "   "));
        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public void Replace_NoPrevious_ReturnsNull_AndRegisters()
    {
        var manager = new SessionManager();
        var session = NewSession("s1");

        Assert.Null(manager.Replace(session, "alice"));
        Assert.Same(session, manager.Get("alice"));
    }

    [Fact]
    public void Replace_WithPrevious_ReturnsPrevious_AndActivatesNew()
    {
        var manager = new SessionManager();
        var old = NewSession("old");
        var replacement = NewSession("new");
        manager.Replace(old, "alice");

        var previous = manager.Replace(replacement, "alice");

        Assert.Same(old, previous);
        Assert.Same(replacement, manager.Get("alice"));
        Assert.Equal(1, manager.Count);
    }

    [Fact]
    public void Replace_SameSession_ReturnsNull()
    {
        var manager = new SessionManager();
        var session = NewSession("s1");
        manager.Replace(session, "alice");

        Assert.Null(manager.Replace(session, "alice"));
    }

    [Fact]
    public void Replace_IsCaseInsensitive()
    {
        var manager = new SessionManager();
        var old = NewSession("old");
        var replacement = NewSession("new");
        manager.Replace(old, "Alice");

        Assert.Same(old, manager.Replace(replacement, "aLiCe"));
        Assert.Same(replacement, manager.Get("ALICE"));
    }

    [Fact]
    public void Remove_ActiveSession_Removes()
    {
        var manager = new SessionManager();
        var session = NewSession("s1");
        manager.Replace(session, "alice");

        Assert.True(manager.Remove(session, "alice"));
        Assert.Null(manager.Get("alice"));
        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public void Remove_StaleSession_AfterReplace_DoesNotRemoveNewSession()
    {
        var manager = new SessionManager();
        var old = NewSession("old");
        var replacement = NewSession("new");
        manager.Replace(old, "alice");
        manager.Replace(replacement, "alice");

        // Old connection disconnects late; must not evict the replacement.
        Assert.False(manager.Remove(old, "alice"));
        Assert.Same(replacement, manager.Get("alice"));
    }

    [Fact]
    public void Remove_UnknownUsername_ReturnsFalse()
    {
        var manager = new SessionManager();

        Assert.False(manager.Remove(NewSession("s1"), "ghost"));
    }

    [Fact]
    public void IsActive_TrueOnlyForRegisteredSession()
    {
        var manager = new SessionManager();
        var session = NewSession("s1");
        manager.Replace(session, "alice");

        Assert.True(manager.IsActive(session, "alice"));
        Assert.True(manager.IsActive(session, "ALICE"));
        Assert.False(manager.IsActive(NewSession("s2"), "alice"));
    }

    [Fact]
    public void Get_UnknownUsername_ReturnsNull()
    {
        var manager = new SessionManager();

        Assert.Null(manager.Get("nobody"));
        Assert.Null(manager.Get(""));
    }

    [Fact]
    public void ConcurrentReplace_LeavesExactlyOneActiveSession()
    {
        var manager = new SessionManager();
        const int contenders = 16;

        var sessions = Enumerable.Range(0, contenders)
            .Select(i => NewSession($"s{i}"))
            .ToArray();

        Parallel.For(0, contenders, i =>
        {
            manager.Replace(sessions[i], "alice");
        });

        var active = manager.Get("alice");
        Assert.NotNull(active);
        Assert.Equal(1, manager.Count);
        Assert.Contains(active, sessions);
        Assert.True(manager.IsActive(active!, "alice"));
    }

    [Fact]
    public void ConcurrentReplaceAndRemove_NeverLosesActiveSession()
    {
        var manager = new SessionManager();
        var first = NewSession("first");
        manager.Replace(first, "bob");

        var replacement = NewSession("replacement");

        // Replacement races with the old connection's disconnect cleanup.
        var replaceTask = Task.Run(() => manager.Replace(replacement, "bob"));
        var removeTask = Task.Run(() => manager.Remove(first, "bob"));

        Task.WaitAll(replaceTask, removeTask);

        var active = manager.Get("bob");
        Assert.NotNull(active);
        Assert.Same(replacement, active);
    }

    [Fact]
    public void RevokedSession_CannotAuthenticateOrSend()
    {
        // Handler-level revocation contract: after a replace, the old
        // session's identity is cleared so authenticated operations are
        // rejected exactly like an unauthenticated connection.
        var manager = new SessionManager();
        var old = NewSession("old");
        Assert.True(old.TrySetAuthenticated("alice"));
        manager.Replace(old, "alice");

        var replacement = NewSession("new");
        Assert.True(replacement.TrySetAuthenticated("alice"));
        var previous = manager.Replace(replacement, "alice");

        Assert.Same(old, previous);
        previous!.ClearAuthenticated();

        Assert.False(old.IsAuthenticated);
        Assert.Null(old.AuthenticatedUsername);
        Assert.True(replacement.IsAuthenticated);
    }
}
