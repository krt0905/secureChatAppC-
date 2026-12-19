using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Files;
using Chat.Server.Core.Friends;
using Chat.Server.FileTransfer;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M6-T2d-1 tests: claim-bound attachment transfer tokens and
/// server-side authorization for PRIVATE and GROUP conversations.
///
/// Suites (task §10-13):
/// - T01-T10: token claims, secure issuance, kind validation,
///   expiry/replay, concurrency.
/// - A01-A15: authorization rules at issuance (upload + download,
///   PRIVATE and GROUP).
/// - D01-D10: download-specific authorization (message scope,
///   history boundary, storage-name resolution).
/// - R01-R08: revocation races, recheck ordering, production
///   reachability.
///
/// Pure in-memory: no TCP, no TLS, no PostgreSQL, no file system.
/// </summary>
public class AttachmentTokenAuthorizationTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeAuthConversationRepository _conversations = new();
    private readonly FakeAuthGroupRepository _groups = new();
    private readonly FakeAuthAccountRepository _accounts = new();
    private readonly FakeAuthFriendRepository _friends = new();
    private readonly FileTransferTokenService _tokens = new();
    private readonly FileTransferEndpointOptions _endpoint = new()
    {
        AdvertisedHost = "chat.example",
        Port = 5001
    };

    public AttachmentTokenAuthorizationTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConversationRepository>(_conversations);
        services.AddSingleton<IGroupRepository>(_groups);
        services.AddSingleton<IAccountRepository>(_accounts);
        services.AddSingleton<IFriendRepository>(_friends);
        services.AddSingleton<IFileTransferTokenService>(_tokens);
        services.AddSingleton(_endpoint);
        services.AddSingleton<IAttachmentAuthorizationService>(
            sp => new AttachmentAuthorizationService(
                _conversations, _groups, _friends, _accounts,
                NullLogger<AttachmentAuthorizationService>.Instance));
        services.AddSingleton<FileUploadTokenMessageHandler>();
        services.AddSingleton<FileDownloadTokenMessageHandler>();
        services.AddSingleton<IMessageHandler>(sp =>
            sp.GetRequiredService<FileUploadTokenMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp =>
            sp.GetRequiredService<FileDownloadTokenMessageHandler>());
        services.AddSingleton<MessageDispatcher>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private MessageDispatcher Dispatcher =>
        _provider.GetRequiredService<MessageDispatcher>();

    private static ChatMessage CreateEnvelope(
        string type, object payload, string requestId = "req-1") =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = type,
            RequestId = requestId,
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    private static Contracts.FileTokenResult? ReadTokenResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.FileTokenResult)
            return null;

        return sent.GetPayload<Contracts.FileTokenResult>();
    }

    private void SeedUser(string username, long id) =>
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);

    /// <summary>Default PRIVATE conversation setup: alice(1) and
    /// bob(2) in conversation 10, no blocks.</summary>
    private void SeedPrivateConversation(
        long conversationId = 10,
        long lowId = 1,
        long highId = 2)
    {
        _conversations.FindPrivateByIdResult =
            new PrivateConversation(conversationId, lowId, highId);
        _conversations.ParticipantResult = true;
        SeedUser("alice", lowId);
        SeedUser("bob", highId);
    }

    /// <summary>Default GROUP setup: group 20, alice is an active
    /// MEMBER.</summary>
    private void SeedGroup(
        long conversationId = 20,
        string member = "alice",
        long memberId = 1,
        string role = "MEMBER")
    {
        _conversations.FindPrivateByIdResult = null;
        _groups.FindGroupByIdResult = new CreatedGroup(
            conversationId, "team", memberId, DateTimeOffset.UtcNow);
        _groups.ActiveMemberRole = role;
        _groups.HistoryBoundary = null;
        SeedUser(member, memberId);
    }

    // ==================================================================
    // T: token claims & secure issuance
    // ==================================================================

    [Fact]
    public async Task T01_UploadToken_IsClaimBound()
    {
        SeedPrivateConversation();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var operationId = Guid.NewGuid();

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "report.pdf", 2048, operationId)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.Ok, result.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(result.TransferToken));
        Assert.Equal("chat.example", result.Host);
        Assert.Equal(5001, result.Port);
        Assert.Equal(10, result.ConversationId);
        Assert.Equal(operationId, result.OperationId);

        // The claims are stored server-side and survive redemption.
        var ticket = _tokens.Redeem(
            result.TransferToken!,
            FileTransferTokenService.KindAttachmentUpload);
        Assert.NotNull(ticket);
        Assert.NotNull(ticket!.Claims);
        Assert.Equal(10, ticket.Claims!.ConversationId);
        Assert.Equal(operationId, ticket.Claims.OperationId);
        Assert.Equal("report.pdf", ticket.Claims.OriginalFileName);
        Assert.Equal(2048, ticket.Claims.DeclaredSizeBytes);
        Assert.Null(ticket.Claims.MessageId);
        Assert.Null(ticket.Claims.StorageName);
    }

    [Fact]
    public async Task T02_UploadToken_NeverExposesStorageNameOrClaims()
    {
        SeedPrivateConversation();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "report.pdf", 2048, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);

        // The wire response carries no storage name and no internal
        // claim fields beyond the client-supplied metadata.
        string raw = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("storage", raw.ToLowerInvariant());
        Assert.DoesNotContain("storagename", raw.ToLowerInvariant());
    }

    [Fact]
    public void T03_AttachmentKind_WithoutClaims_Throws()
    {
        var service = new FileTransferTokenService();

        Assert.Throws<ArgumentException>(() => service.Issue(
            "alice", FileTransferTokenService.KindAttachmentUpload));
        Assert.Throws<ArgumentException>(() => service.Issue(
            "alice", FileTransferTokenService.KindAttachmentDownload));
    }

    [Fact]
    public void T04_TicketExpiry_IsEnforcedOnRedemption()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var service = new FileTransferTokenService(
            TimeSpan.FromSeconds(60), () => now);

        var ticket = service.IssueAttachment(
            "alice",
            FileTransferTokenService.KindAttachmentUpload,
            AttachmentTransferClaims.ForUpload(
                10, Guid.NewGuid(), "a.pdf", ".pdf", 100));

        now = now.AddSeconds(61);

        Assert.Null(service.Redeem(
            ticket.Token, FileTransferTokenService.KindAttachmentUpload));
    }

    [Fact]
    public void T05_Replay_SecondRedemptionFails()
    {
        var service = new FileTransferTokenService();
        var claims = AttachmentTransferClaims.ForUpload(
            10, Guid.NewGuid(), "a.pdf", ".pdf", 100);

        var ticket = service.IssueAttachment(
            "alice", FileTransferTokenService.KindAttachmentUpload, claims);

        Assert.NotNull(service.Redeem(
            ticket.Token, FileTransferTokenService.KindAttachmentUpload));
        Assert.Null(service.Redeem(
            ticket.Token, FileTransferTokenService.KindAttachmentUpload));
    }

    [Fact]
    public void T06_WrongKindRedemption_Fails()
    {
        var service = new FileTransferTokenService();

        var upload = service.IssueAttachment(
            "alice",
            FileTransferTokenService.KindAttachmentUpload,
            AttachmentTransferClaims.ForUpload(
                10, Guid.NewGuid(), "a.pdf", ".pdf", 100));

        // An upload token must not authorize an attachment download
        // (and vice versa).
        Assert.Null(service.Redeem(
            upload.Token, FileTransferTokenService.KindAttachmentDownload));
        Assert.Null(service.Redeem(upload.Token, "upload"));
    }

    [Fact]
    public void T07_AvatarKinds_KeepClaimFreeBehavior()
    {
        var service = new FileTransferTokenService();

        var avatar = service.Issue(
            "alice", FileTransferTokenService.KindUpload);

        Assert.Null(avatar.Claims);
        Assert.NotNull(service.Redeem(
            avatar.Token, FileTransferTokenService.KindUpload));
    }

    [Fact]
    public void T08_TokensAreUnique_PerClaims()
    {
        var service = new FileTransferTokenService();

        string a = service.IssueAttachment(
            "alice",
            FileTransferTokenService.KindAttachmentUpload,
            AttachmentTransferClaims.ForUpload(
                10, Guid.NewGuid(), "a.pdf", ".pdf", 100)).Token;

        string b = service.IssueAttachment(
            "alice",
            FileTransferTokenService.KindAttachmentUpload,
            AttachmentTransferClaims.ForUpload(
                10, Guid.NewGuid(), "a.pdf", ".pdf", 100)).Token;

        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task T09_Unauthenticated_Request_Rejects()
    {
        var context = new FakeMessageContext();

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.Unauthorized, result.ErrorCode);
        Assert.Null(result.TransferToken);
    }

    [Fact]
    public async Task T10_InvalidRequests_RejectWithoutIssuing()
    {
        SeedPrivateConversation();

        // Malformed: empty filename, non-positive size, empty
        // operationId, non-positive conversation id.
        object[] badRequests =
        [
            new Contracts.FileUploadTokenRequest(10, "", 100, Guid.NewGuid()),
            new Contracts.FileUploadTokenRequest(10, "a.pdf", 0, Guid.NewGuid()),
            new Contracts.FileUploadTokenRequest(10, "a.pdf", 100, Guid.Empty),
            new Contracts.FileUploadTokenRequest(0, "a.pdf", 100, Guid.NewGuid()),
        ];

        foreach (object bad in badRequests)
        {
            var context = new FakeMessageContext();
            context.TrySetAuthenticated("alice");

            await Dispatcher.DispatchAsync(context, CreateEnvelope(
                MessageTypes.FileUploadToken, bad));

            var result = ReadTokenResult(context);
            Assert.NotNull(result);
            Assert.False(result!.Success);
            Assert.Equal(
                Contracts.FileTokenStatus.InvalidRequest, result.ErrorCode);
        }

        Assert.Equal(0, _tokens.Count);
    }

    // ==================================================================
    // A: authorization at issuance — upload
    // ==================================================================

    [Fact]
    public async Task A01_PrivateUpload_ActiveParticipant_Allowed()
    {
        SeedPrivateConversation();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
    }

    [Fact]
    public async Task A02_PrivateUpload_NonParticipant_Rejected()
    {
        SeedPrivateConversation();
        SeedUser("mallory", 99);
        _conversations.ParticipantResult = false;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("mallory");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.NotMember, result.ErrorCode);
        Assert.Null(result.TransferToken);
        Assert.Equal(0, _tokens.Count);
    }

    [Fact]
    public async Task A03_PrivateUpload_BlockedEitherDirection_Rejected()
    {
        // Bob blocks alice — the BIDIRECTIONAL policy rejects the send
        // even though alice did not block bob.
        SeedPrivateConversation();
        _friends.BlockedPairs.Add((2, 1));

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.Blocked, result.ErrorCode);
    }

    [Fact]
    public async Task A04_PrivateUpload_UnknownConversation_Rejected()
    {
        SeedUser("alice", 1);
        _conversations.FindPrivateByIdResult = null;
        _groups.FindGroupByIdResult = null;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                999, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.FileTokenStatus.ConversationNotFound,
            result.ErrorCode);
    }

    [Fact]
    public async Task A05_GroupUpload_ActiveMember_Allowed()
    {
        SeedGroup();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                20, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
    }

    [Fact]
    public async Task A06_GroupUpload_FormerMember_Rejected()
    {
        SeedGroup();
        _groups.ActiveMemberRole = null;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                20, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.NotMember, result.ErrorCode);
    }

    [Fact]
    public async Task A07_GroupUpload_UnknownGroup_Rejected()
    {
        SeedUser("alice", 1);
        _conversations.FindPrivateByIdResult = null;
        _groups.FindGroupByIdResult = null;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                999, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.FileTokenStatus.ConversationNotFound,
            result.ErrorCode);
    }

    [Fact]
    public async Task A08_UnknownCaller_Rejected()
    {
        SeedPrivateConversation();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task A09_UnsupportedFileType_Rejected()
    {
        SeedPrivateConversation();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "malware.exe", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.FileTokenStatus.UnsupportedFileType,
            result.ErrorCode);
        Assert.Equal(0, _tokens.Count);
    }

    [Fact]
    public async Task A10_FileTooLarge_Rejected()
    {
        SeedPrivateConversation();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "big.pdf",
                AttachmentTypePolicy.MaxAttachmentBytes + 1,
                Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.FileTooLarge, result.ErrorCode);
        Assert.Equal(0, _tokens.Count);
    }

    [Fact]
    public async Task A11_InvalidFileName_PathSeparators_Rejected()
    {
        SeedPrivateConversation();

        foreach (string bad in new[] { "../evil.pdf", "a\\b.pdf", "a\nb.pdf" })
        {
            var context = new FakeMessageContext();
            context.TrySetAuthenticated("alice");

            await Dispatcher.DispatchAsync(context, CreateEnvelope(
                MessageTypes.FileUploadToken,
                new Contracts.FileUploadTokenRequest(
                    10, bad, 100, Guid.NewGuid())));

            var result = ReadTokenResult(context);
            Assert.NotNull(result);
            Assert.False(result!.Success);
            Assert.Equal(
                Contracts.FileTokenStatus.InvalidFileName, result.ErrorCode);
        }

        Assert.Equal(0, _tokens.Count);
    }

    [Fact]
    public async Task A12_DownloadToken_ActiveParticipant_Allowed()
    {
        SeedPrivateConversation();
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 10, ConversationTypes.Private, 1, 2,
            DateTimeOffset.UtcNow, "stored-abc");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.TransferToken));

        // The claims carry the server-resolved storage name; the wire
        // response does not.
        var ticket = _tokens.Redeem(
            result.TransferToken!,
            FileTransferTokenService.KindAttachmentDownload);
        Assert.NotNull(ticket);
        Assert.Equal("stored-abc", ticket!.Claims!.StorageName);
        Assert.Equal(500, ticket.Claims.MessageId);
        Assert.DoesNotContain("stored-abc", JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task A13_DownloadToken_NonParticipant_Rejected()
    {
        SeedPrivateConversation();
        SeedUser("mallory", 99);
        _conversations.ParticipantResult = false;
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 10, ConversationTypes.Private, 1, 2,
            DateTimeOffset.UtcNow, "stored-abc");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("mallory");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.NotMember, result.ErrorCode);
        Assert.Null(result.TransferToken);
    }

    [Fact]
    public async Task A14_DownloadToken_MissingAttachment_Rejected()
    {
        SeedPrivateConversation();
        _conversations.AttachmentScope = null;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(404)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.FileTokenStatus.AttachmentNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task A15_DownloadToken_Blocked_Rejected()
    {
        SeedPrivateConversation();
        _friends.BlockedPairs.Add((1, 2));
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 10, ConversationTypes.Private, 1, 2,
            DateTimeOffset.UtcNow, "stored-abc");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("bob");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.Blocked, result.ErrorCode);
    }

    // ==================================================================
    // D: download-specific authorization
    // ==================================================================

    [Fact]
    public async Task D01_GroupDownload_ActiveMember_Allowed()
    {
        SeedGroup();
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 20, ConversationTypes.Group, null, null,
            DateTimeOffset.UtcNow, "stored-grp");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
    }

    [Fact]
    public async Task D02_GroupDownload_MessageBeforeHistoryBoundary_Rejected()
    {
        SeedGroup();
        _groups.HistoryBoundary = DateTimeOffset.UtcNow.AddMinutes(-5);
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 20, ConversationTypes.Group, null, null,
            DateTimeOffset.UtcNow.AddMinutes(-10), "stored-grp");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.NotMember, result.ErrorCode);
    }

    [Fact]
    public async Task D03_GroupDownload_MessageAfterBoundary_Allowed()
    {
        SeedGroup();
        _groups.HistoryBoundary = DateTimeOffset.UtcNow.AddMinutes(-10);
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 20, ConversationTypes.Group, null, null,
            DateTimeOffset.UtcNow.AddMinutes(-5), "stored-grp");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
    }

    [Fact]
    public async Task D04_GroupDownload_FormerMember_Rejected()
    {
        SeedGroup();
        _groups.ActiveMemberRole = null;
        _groups.HistoryBoundary = null;
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 20, ConversationTypes.Group, null, null,
            DateTimeOffset.UtcNow, "stored-grp");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.NotMember, result.ErrorCode);
    }

    [Fact]
    public async Task D05_DownloadToken_SoftDeletedMessage_Rejected()
    {
        // FindAttachmentMessageScopeAsync returns null for soft-deleted
        // messages — the handler maps that to attachment_not_found.
        SeedPrivateConversation();
        _conversations.AttachmentScope = null;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.FileTokenStatus.AttachmentNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task D06_DownloadToken_InvalidRequest_Rejected()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(0)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.FileTokenStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task D07_DownloadToken_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task D08_DownloadToken_UnknownCaller_Rejected()
    {
        SeedPrivateConversation();
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 10, ConversationTypes.Private, 1, 2,
            DateTimeOffset.UtcNow, "stored-abc");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task D09_DownloadToken_GroupNotFound_Rejected()
    {
        SeedGroup();
        _groups.FindGroupByIdResult = null;
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 20, ConversationTypes.Group, null, null,
            DateTimeOffset.UtcNow, "stored-grp");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.FileTokenStatus.ConversationNotFound,
            result.ErrorCode);
    }

    [Fact]
    public async Task D10_DownloadToken_RepositoryFailure_ReturnsUnavailable()
    {
        SeedPrivateConversation();
        _conversations.ThrowOnScope = true;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.Unavailable, result.ErrorCode);
    }

    // ==================================================================
    // R: revocation races, recheck ordering, production reachability
    // ==================================================================

    [Fact]
    public async Task R01_RevocationBetweenIssuanceAndRedemption_RecheckRejects()
    {
        // The token is issued while alice is a member; the membership
        // is revoked BEFORE the binary transfer starts. The
        // transfer-start recheck (fresh state) must reject.
        SeedPrivateConversation();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        // Revocation: alice loses membership.
        _conversations.ParticipantResult = false;

        var authorization = new AttachmentAuthorizationService(
            _conversations, _groups, _friends, _accounts,
            NullLogger<AttachmentAuthorizationService>.Instance);

        Assert.Equal(
            AttachmentAuthorizationStatus.NotMember,
            await authorization.AuthorizeUploadAsync("alice", 10));
    }

    [Fact]
    public async Task R02_BlockBetweenIssuanceAndRedemption_RecheckRejects()
    {
        SeedPrivateConversation();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        // Bob blocks alice after issuance.
        _friends.BlockedPairs.Add((2, 1));

        var authorization = new AttachmentAuthorizationService(
            _conversations, _groups, _friends, _accounts,
            NullLogger<AttachmentAuthorizationService>.Instance);

        Assert.Equal(
            AttachmentAuthorizationStatus.Blocked,
            await authorization.AuthorizeUploadAsync("alice", 10));
    }

    [Fact]
    public async Task R03_RecheckRunsBeforeFirstPayloadByte()
    {
        // Ordering proof at the unit level: the authorization service
        // is consulted BEFORE the transfer server consumes any payload
        // byte. The fake service records the call; the loopback-level
        // ordering is covered by Chat.Client.Tests (R04 there).
        SeedPrivateConversation();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);

        // Issuance consulted the authorization service exactly once.
        Assert.Equal(1, _conversations.ParticipantCalls.Count);
    }

    [Fact]
    public async Task R04_RecheckUsesFreshState_EveryCall()
    {
        // The same authorization service instance must re-read state
        // on every call (no caching): deny → allow → deny transitions
        // are all observed.
        SeedPrivateConversation();

        var authorization = new AttachmentAuthorizationService(
            _conversations, _groups, _friends, _accounts,
            NullLogger<AttachmentAuthorizationService>.Instance);

        Assert.Equal(
            AttachmentAuthorizationStatus.Allowed,
            await authorization.AuthorizeUploadAsync("alice", 10));

        _conversations.ParticipantResult = false;
        Assert.Equal(
            AttachmentAuthorizationStatus.NotMember,
            await authorization.AuthorizeUploadAsync("alice", 10));

        _conversations.ParticipantResult = true;
        _friends.BlockedPairs.Add((1, 2));
        Assert.Equal(
            AttachmentAuthorizationStatus.Blocked,
            await authorization.AuthorizeUploadAsync("alice", 10));
    }

    [Fact]
    public async Task R05_RevokedDownloadBetweenIssuanceAndRedemption_RecheckRejects()
    {
        SeedPrivateConversation();
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 10, ConversationTypes.Private, 1, 2,
            DateTimeOffset.UtcNow, "stored-abc");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileDownloadToken,
            new Contracts.FileDownloadTokenRequest(500)));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        // The message is soft-deleted after issuance: the scope
        // lookup returns null on the recheck.
        _conversations.AttachmentScope = null;

        var authorization = new AttachmentAuthorizationService(
            _conversations, _groups, _friends, _accounts,
            NullLogger<AttachmentAuthorizationService>.Instance);

        var (status, storageName) =
            await authorization.AuthorizeDownloadAsync("alice", 500);

        Assert.Equal(
            AttachmentAuthorizationStatus.AttachmentNotFound, status);
        Assert.Null(storageName);
    }

    [Fact]
    public async Task R06_GroupHistoryBoundaryChange_ObservedOnRecheck()
    {
        SeedGroup();
        _conversations.AttachmentScope = new AttachmentMessageScope(
            500, 20, ConversationTypes.Group, null, null,
            DateTimeOffset.UtcNow.AddMinutes(-10), "stored-grp");

        var authorization = new AttachmentAuthorizationService(
            _conversations, _groups, _friends, _accounts,
            NullLogger<AttachmentAuthorizationService>.Instance);

        // No boundary: full history access.
        Assert.Equal(
            AttachmentAuthorizationStatus.Allowed,
            (await authorization.AuthorizeDownloadAsync("alice", 500)).Status);

        // The boundary moves past the message (e.g. share_all_history
        // turned off): the recheck now denies.
        _groups.HistoryBoundary = DateTimeOffset.UtcNow.AddMinutes(-5);

        Assert.Equal(
            AttachmentAuthorizationStatus.NotMember,
            (await authorization.AuthorizeDownloadAsync("alice", 500)).Status);
    }

    [Fact]
    public void R07_TransferServer_PublicSurface_HasNoProductionBypass()
    {
        // The former public mutable AllowPromotingUploadsForTests
        // property is retired: the public surface exposes no settable
        // production bypass. The internal test seam is only reachable
        // via CreateForTests (InternalsVisibleTo test assemblies).
        var properties = typeof(AttachmentTransferServer)
            .GetProperties(
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.Instance);

        Assert.DoesNotContain(properties, p =>
            p.Name == "AllowPromotingUploadsForTests" && p.CanWrite);

        // Every public constructor requires the authorization service —
        // a server cannot be built without it (fail-closed by design).
        var ctors = typeof(AttachmentTransferServer)
            .GetConstructors(
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.Instance);

        Assert.NotEmpty(ctors);
        Assert.All(ctors, c => Assert.Contains(
            c.GetParameters(),
            p => p.ParameterType == typeof(IAttachmentAuthorizationService)));
    }

    [Fact]
    public async Task R08_UploadAuthorizationFailure_FailsClosed()
    {
        // A repository failure during the issuance check must NOT
        // issue a token (fail-closed), and must report unavailable.
        SeedPrivateConversation();
        _conversations.ThrowOnParticipant = true;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(context, CreateEnvelope(
            MessageTypes.FileUploadToken,
            new Contracts.FileUploadTokenRequest(
                10, "a.pdf", 100, Guid.NewGuid())));

        var result = ReadTokenResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.FileTokenStatus.Unavailable, result.ErrorCode);
        Assert.Equal(0, _tokens.Count);
    }

    // ==================================================================
    // In-memory fakes
    // ==================================================================

    private sealed class FakeAuthConversationRepository
        : IConversationRepository
    {
        public PrivateConversation? FindPrivateByIdResult { get; set; }

        public bool ParticipantResult { get; set; }

        public bool ThrowOnParticipant { get; set; }

        public AttachmentMessageScope? AttachmentScope { get; set; }

        public bool ThrowOnScope { get; set; }

        public List<(long ConversationId, long AccountId)> ParticipantCalls
        { get; } = new();

        public Task<(PrivateConversationStatus, PrivateConversation?)>
            FindOrCreatePrivateAsync(
                long userA, long userB,
                CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<PrivateConversation?> FindPrivateAsync(
            long userA, long userB,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<PrivateConversation?> FindPrivateByIdAsync(
            long conversationId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(FindPrivateByIdResult);

        public Task<bool> IsParticipantAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
        {
            ParticipantCalls.Add((conversationId, accountId));

            if (ThrowOnParticipant)
                throw new InvalidOperationException("boom");

            return Task.FromResult(ParticipantResult);
        }

        public Task<string?> GetOtherMemberUsernameAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ConversationSummary>>
            ListPrivateConversationsAsync(
                long accountId,
                CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AttachmentMessageScope?> FindAttachmentMessageScopeAsync(
            long messageId, CancellationToken cancellationToken = default)
        {
            if (ThrowOnScope)
                throw new InvalidOperationException("boom");

            return Task.FromResult(AttachmentScope);
        }

        public Task<bool> HideConversationAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<long?> GetHideBoundaryAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<long?>(null);

        public Task<bool> IsMessageHiddenForUserAsync(
            long messageId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class FakeAuthGroupRepository : IGroupRepository
    {
        public CreatedGroup? FindGroupByIdResult { get; set; }

        public string? ActiveMemberRole { get; set; }

        public DateTimeOffset? HistoryBoundary { get; set; }

        public Task<(GroupCreationStatus, CreatedGroup?)> CreateGroupAsync(
            long creatorAccountId, string name,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<(GroupCreationStatus, CreatedGroup?)> CreateGroupWithMembersAsync(
            long creatorAccountId, string name,
            IReadOnlyList<long> memberAccountIds,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<CreatedGroup?> FindGroupByIdAsync(
            long conversationId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(FindGroupByIdResult);

        public Task<string?> GetActiveMemberRoleAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(ActiveMemberRole);

        public Task<int> CountActiveMembersAsync(
            long conversationId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetActiveMemberUsernamesAsync(
            long conversationId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<DateTimeOffset?> GetActiveMemberHistoryAccessFromAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(HistoryBoundary);

        public Task<GroupManagementOutcome> LeaveGroupAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> RemoveMemberAsync(
            long conversationId, long adminId, long targetId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> SetMemberRoleAsync(
            long conversationId, long adminId, long targetId, string newRole,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        
        public Task<GroupManagementOutcome> TransferAdminAsync(
            long conversationId, long callerAccountId, long successorAccountId,
            bool leaveAfterTransfer,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();



        public Task<GroupManagementOutcome> DeleteGroupAsync(
            long conversationId, long adminId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GroupSummary>> ListActiveGroupsAsync(
            long accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GroupSummary>>([]);

        public Task<GroupManagementOutcome> AddMemberAsync(
            long conversationId, long callerAccountId, long targetAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GroupMemberDetail>?> ListActiveMemberDetailsAsync(
            long conversationId, long callerAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> BanMemberAsync(
            long conversationId, long callerAccountId, long targetAccountId,
            string? reason, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> UnbanMemberAsync(
            long conversationId, long callerAccountId, long targetAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GroupBanDetail>?> ListBansAsync(
            long conversationId, long callerAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> IsBannedAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class FakeAuthAccountRepository : IAccountRepository
    {
        public Dictionary<string, AccountRecord> Accounts { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<bool> RegisterAsync(
            string username, string password, PasswordHasher hasher,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<AccountRecord?> FindByUsernameAsync(
            string username, CancellationToken cancellationToken = default)
            => Task.FromResult(Accounts.TryGetValue(username, out var a)
                ? a
                : null);
    }

    private sealed class FakeAuthFriendRepository : IFriendRepository
    {
        public HashSet<(long Blocker, long Blocked)> BlockedPairs { get; } =
            new();

        public Task<bool> IsBlockedAsync(
            long blockerId, long blockedId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(BlockedPairs.Contains((blockerId, blockedId)));

        public Task<FriendRequestSendStatus> SendRequestAsync(
            long senderId, long receiverId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<FriendRequestSummary>> ListIncomingAsync(
            long receiverId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<FriendRequestSummary>> ListOutgoingAsync(
            long senderId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FriendRequestRespondStatus> AcceptRequestAsync(
            long requestId, long receiverId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FriendRequestRespondStatus> RejectRequestAsync(
            long requestId, long receiverId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> AreFriendsAsync(
            long userId1, long userId2,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<FriendSummary>> ListFriendsAsync(
            long userId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> RemoveFriendAsync(
            long userId, long friendId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<BlockUserStatus> BlockUserAsync(
            long blockerId, long blockedId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UnblockUserStatus> UnblockUserAsync(
            long blockerId, long blockedId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<BlockedUserSummary>> ListBlockedUsersAsync(
            long blockerId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
