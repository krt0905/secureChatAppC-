using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M4-T1 handler unit tests for users.search (P0 USER-04).
/// Pure in-memory: no TCP, no TLS, no PostgreSQL. Uses
/// FakeMessageContext (records sent envelopes) and the shared
/// FakeUserProfileRepository.
/// </summary>
public class UserSearchHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeUserProfileRepository _fakeProfiles;

    public UserSearchHandlerTests()
    {
        _fakeProfiles = new FakeUserProfileRepository();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IUserProfileRepository>(_fakeProfiles);
        services.AddSingleton<UserSearchMessageHandler>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private UserSearchMessageHandler Handler =>
        _provider.GetRequiredService<UserSearchMessageHandler>();

    private static ChatMessage CreateEnvelope(object payload) =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = MessageTypes.UsersSearch,
            RequestId = "req-1",
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    private static Contracts.UsersSearchResult? ReadResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.UsersSearchResult)
            return null;

        return sent.GetPayload<Contracts.UsersSearchResult>();
    }

    private void SeedUsers()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice Anderson", null, null);
        _fakeProfiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob Brown", "avatar-bob.png", null);
        _fakeProfiles.Profiles["carol"] = new UserProfileRecord(
            3, "carol", "alice fan", null, null);
    }

    // ------------------------------------------------------------------
    // Authentication
    // ------------------------------------------------------------------

    [Fact]
    public async Task Unauthenticated_Search_IsRejected()
    {
        var context = new FakeMessageContext();

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("alice")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
        Assert.Empty(result.Users);
    }

    // ------------------------------------------------------------------
    // Validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task EmptyQuery_IsRejected()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("   ")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_query", result.ErrorCode);
    }

    [Fact]
    public async Task OversizedQuery_IsRejected()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch(new string('a', 101))));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_query", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Matching
    // ------------------------------------------------------------------

    [Fact]
    public async Task SearchByUsername_PartialMatch_FindsUsers()
    {
        SeedUsers();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("carol");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("ali")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);
        Assert.Contains(result.Users, u => u.Username == "alice");
    }

    [Fact]
    public async Task Search_IsCaseInsensitive()
    {
        SeedUsers();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("carol");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("ALI")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Contains(result.Users, u => u.Username == "alice");
    }

    [Fact]
    public async Task SearchByDisplayName_PartialMatch_FindsUsers()
    {
        SeedUsers();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("Brown")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Contains(result.Users, u => u.Username == "bob");
    }

    [Fact]
    public async Task Search_MatchesDisplayNameCaseInsensitively()
    {
        // "alice fan" is carol's display name; searching "FAN" must
        // find carol even though her username does not contain it.
        SeedUsers();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("FAN")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Contains(result.Users, u => u.Username == "carol");
    }

    // ------------------------------------------------------------------
    // Privacy
    // ------------------------------------------------------------------

    [Fact]
    public async Task Search_ExcludesRequestingUser()
    {
        SeedUsers();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("alice")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        // "alice" matches alice (username) and carol ("alice fan"),
        // but the requesting user alice must never appear.
        Assert.DoesNotContain(result.Users, u => u.Username == "alice");
        Assert.Contains(result.Users, u => u.Username == "carol");
    }

    [Fact]
    public async Task Search_ReturnsPublicDataOnly()
    {
        SeedUsers();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);

        var bob = Assert.Single(result!.Users);
        Assert.Equal("bob", bob.Username);
        Assert.Equal("Bob Brown", bob.DisplayName);
        Assert.Equal("avatar-bob.png", bob.AvatarPath);
        // The wire payload must not contain any sensitive fields.
        string raw = context.SingleSent()!.Payload.ToString();
        Assert.DoesNotContain("password", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("salt", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("session", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bio", raw, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // Ordering and limits
    // ------------------------------------------------------------------

    [Fact]
    public async Task Search_ResultsAreDeterministicallyOrdered()
    {
        SeedUsers();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("o")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        // bob ("Bob Brown") matches; results must be username-ordered.
        var usernames = result.Users.Select(u => u.Username).ToList();
        Assert.Equal(
            usernames.OrderBy(u => u, StringComparer.Ordinal).ToList(),
            usernames);
    }

    [Fact]
    public async Task Search_ResultCountIsCapped()
    {
        for (int i = 0; i < 25; i++)
        {
            string name = $"bulkuser{i:00}";
            _fakeProfiles.Profiles[name] = new UserProfileRecord(
                i + 1, name, $"Bulk User {i}", null, null);
        }

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("outsider");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("bulkuser")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(UserSearchMessageHandler.MaxResults, result.Users.Count);
    }

    // ------------------------------------------------------------------
    // Empty results
    // ------------------------------------------------------------------

    [Fact]
    public async Task Search_NoMatches_ReturnsSuccessWithEmptyList()
    {
        SeedUsers();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(new Contracts.UsersSearch("zzz_nomatch")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Empty(result.Users);
    }

    // ------------------------------------------------------------------
    // RequestId correlation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Search_Response_PreservesRequestId()
    {
        SeedUsers();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            new ChatMessage
            {
                Version = ProtocolVersion.V1,
                Type = MessageTypes.UsersSearch,
                RequestId = "corr-search-7",
                Payload = JsonSerializer.SerializeToElement(
                    new Contracts.UsersSearch("ali"))
            });

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersSearchResult, sent!.Type);
        Assert.Equal("corr-search-7", sent.RequestId);
    }
}
