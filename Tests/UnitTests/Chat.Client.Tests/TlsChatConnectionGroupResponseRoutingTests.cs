using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Chat.Client.Infrastructure;
using Chat.Protocol;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// Whitelist-fix regression tests: the four solicited response types
/// that were missing from the ReceiveLoopAsync pending-response
/// whitelist must be correlated to their pending request waiters via
/// the envelope RequestId.
///
/// Root cause (added-members-cannot-see-a-new-group bug): the client's
/// receive loop whitelisted every profile-response type EXCEPT
/// groups.list_result, groups.members_result, groups.add_member_result
/// and private.unread_count_result. The server's success responses fell
/// through to MessageReceived, the pending waiters were never resolved,
/// and ListGroupsAsync / ListGroupMembersAsync / AddGroupMemberAsync /
/// GetUnreadCountAsync / MarkConversationReadAsync each timed out after
/// 15 s — even though the server had committed the work (server log:
/// "User imc listed 9 group(s)." while the client threw
/// TimeoutException in ListGroupsAsync).
///
/// Coverage:
///   R01 groups.list_result completes the correct waiter.
///   R02 groups.members_result completes the correct waiter.
///   R03 groups.add_member_result completes the correct waiter.
///   R04 private.unread_count_result completes the correct waiter.
///   R05 RequestId correlation remains correct.
///   R06 unsolicited groups.event still reaches MessageReceived.
///   R07 unsolicited groups.received still reaches MessageReceived.
///   R08 unsolicited private.received still reaches MessageReceived.
///   R09 timeout behavior remains correct for genuinely missing
///       responses.
///   R10 concurrent requests do not receive each other's responses.
///
/// Uses a real TLS loopback (in-memory self-signed certificate,
/// ephemeral 127.0.0.1 port). Every read/write is bounded by a hard
/// timeout and all resources are disposed so a failure fails fast
/// instead of hanging.
/// </summary>
public sealed class TlsChatConnectionGroupResponseRoutingTests
{
    private static readonly TimeSpan TestTimeout =
        TimeSpan.FromSeconds(10);

    // ------------------------------------------------------------------
    // R01: groups.list_result completes the correct waiter.
    // ------------------------------------------------------------------
    [Fact]
    public async Task ListGroupsAsync_ServerSuccessResult_IsCorrelated()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.GroupsListResult> listTask =
                client.ListGroupsAsync();

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal(MessageTypes.GroupsList, request.Type);
            Assert.False(string.IsNullOrEmpty(request.RequestId));

            await server.SendGroupsListResultAsync(
                request.RequestId,
                success: true,
                TestTimeout);

            Contracts.GroupsListResult response =
                await listTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Single(response.Groups);
            Assert.Equal(34, response.Groups[0].ConversationId);
            Assert.Equal("diag-imc-vis", response.Groups[0].GroupName);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // R02: groups.members_result completes the correct waiter.
    // ------------------------------------------------------------------
    [Fact]
    public async Task ListGroupMembersAsync_ServerSuccessResult_IsCorrelated()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.GroupsMembersResult> membersTask =
                client.ListGroupMembersAsync(34);

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal(MessageTypes.GroupsMembers, request.Type);

            await server.SendGroupsMembersResultAsync(
                request.RequestId,
                success: true,
                TestTimeout);

            Contracts.GroupsMembersResult response =
                await membersTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Equal("diag-imc-vis", response.GroupName);
            Assert.Equal(2, response.Members.Count);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // R03: groups.add_member_result completes the correct waiter.
    // ------------------------------------------------------------------
    [Fact]
    public async Task AddGroupMemberAsync_ServerSuccessResult_IsCorrelated()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.GroupsAddMemberResult> addTask =
                client.AddGroupMemberAsync(34, "imc");

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal(MessageTypes.GroupsAddMember, request.Type);

            await server.SendGroupsAddMemberResultAsync(
                request.RequestId,
                success: true,
                TestTimeout);

            Contracts.GroupsAddMemberResult response =
                await addTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Equal(Contracts.GroupAddMemberStatus.Ok,
                response.ErrorCode);
            Assert.Equal(34, response.ConversationId);
            Assert.Equal("imc", response.TargetUsername);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // R04: private.unread_count_result completes the correct waiter
    //      (both the unread-count request and the mark-read ACK share
    //      this single response type).
    // ------------------------------------------------------------------
    [Fact]
    public async Task GetUnreadCountAsync_ServerSuccessResult_IsCorrelated()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.UnreadCountResult> countTask =
                client.GetUnreadCountAsync(34);

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal(MessageTypes.PrivateUnreadCountGet, request.Type);

            await server.SendUnreadCountResultAsync(
                request.RequestId,
                unreadCount: 7,
                TestTimeout);

            Contracts.UnreadCountResult response =
                await countTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Equal(7, response.UnreadCount);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task MarkConversationReadAsync_ServerAck_IsCorrelated()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.UnreadCountResult> markTask =
                client.MarkConversationReadAsync(34, 120);

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal(MessageTypes.PrivateMarkRead, request.Type);

            await server.SendUnreadCountResultAsync(
                request.RequestId,
                unreadCount: null,
                TestTimeout);

            Contracts.UnreadCountResult response =
                await markTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Null(response.UnreadCount);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // R05: RequestId correlation remains correct — a response carrying
    //      a DIFFERENT RequestId must not complete the waiter.
    // ------------------------------------------------------------------
    [Fact]
    public async Task ListGroupsAsync_ResponseWithForeignRequestId_DoesNotCompleteWaiter()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.GroupsListResult> listTask =
                client.ListGroupsAsync();

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            // A response for some OTHER pending request id must not
            // resolve THIS waiter.
            await server.SendGroupsListResultAsync(
                "foreign-request-id",
                success: true,
                TestTimeout);

            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await listTask.WaitAsync(TimeSpan.FromSeconds(1)));

            Assert.False(listTask.IsCompleted);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // R06/R07/R08: unsolicited push events must still reach
    // MessageReceived — they must NOT be swallowed by the whitelist.
    // ------------------------------------------------------------------
    [Fact]
    public async Task UnsolicitedPushes_StillReachMessageReceived()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        var pushes = new List<ChatMessage>();
        using var gate = new SemaphoreSlim(0, 3);

        client.MessageReceived += message =>
        {
            pushes.Add(message);
            gate.Release();
        };

        try
        {
            await server.SendPushAsync(
                MessageTypes.GroupsEvent,
                TestTimeout);
            await server.SendPushAsync(
                MessageTypes.GroupsReceived,
                TestTimeout);
            await server.SendPushAsync(
                MessageTypes.PrivateReceived,
                TestTimeout);

            for (int i = 0; i < 3; i++)
            {
                Assert.True(await gate.WaitAsync(TestTimeout),
                    $"Push #{i + 1} never reached MessageReceived.");
            }

            Assert.Equal(3, pushes.Count);
            Assert.Contains(pushes, m => m.Type == MessageTypes.GroupsEvent);
            Assert.Contains(pushes, m => m.Type == MessageTypes.GroupsReceived);
            Assert.Contains(pushes, m => m.Type == MessageTypes.PrivateReceived);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // R09: timeout behavior remains correct for genuinely missing
    //      responses — the waiter must still time out after 15 s.
    // ------------------------------------------------------------------
    [Fact]
    public async Task ListGroupsAsync_NoServerResponse_TimesOut()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.GroupsListResult> listTask =
                client.ListGroupsAsync();

            // The server never answers. The client's own 15 s timeout
            // must fire — bounded here by the test timeout so a
            // regression to "hangs forever" also fails fast.
            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await listTask.WaitAsync(TimeSpan.FromSeconds(20)));

            Assert.True(listTask.IsFaulted);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // R10: concurrent requests do not receive each other's responses —
    //      each waiter is resolved only by its own RequestId.
    // ------------------------------------------------------------------
    [Fact]
    public async Task ConcurrentRequests_EachWaiterGetsItsOwnResponse()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.GroupsListResult> listTask =
                client.ListGroupsAsync();
            Task<Contracts.GroupsMembersResult> membersTask =
                client.ListGroupMembersAsync(34);

            ChatMessage first = await server.ReadNextMessageAsync(
                TestTimeout);
            ChatMessage second = await server.ReadNextMessageAsync(
                TestTimeout);

            // Answer in REVERSE order to prove correlation is by
            // RequestId, not by arrival order.
            if (first.Type == MessageTypes.GroupsList)
            {
                await server.SendGroupsMembersResultAsync(
                    second.RequestId, success: true, TestTimeout);
                await server.SendGroupsListResultAsync(
                    first.RequestId, success: true, TestTimeout);
            }
            else
            {
                await server.SendGroupsListResultAsync(
                    second.RequestId, success: true, TestTimeout);
                await server.SendGroupsMembersResultAsync(
                    first.RequestId, success: true, TestTimeout);
            }

            Contracts.GroupsListResult listResponse =
                await listTask.WaitAsync(TestTimeout);
            Contracts.GroupsMembersResult membersResponse =
                await membersTask.WaitAsync(TestTimeout);

            Assert.True(listResponse.Success);
            Assert.Single(listResponse.Groups);
            Assert.True(membersResponse.Success);
            Assert.Equal(2, membersResponse.Members.Count);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static X509Certificate2 CreateSelfSigned()
    {
        using RSA rsa = RSA.Create(2048);

        var request = new CertificateRequest(
            "CN=localhost",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));

        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") },
                true));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        X509Certificate2 created = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddYears(1));

        // Windows SChannel cannot use ephemeral keys for the server
        // side of a TLS handshake; round-tripping through PFX gives the
        // certificate a persisted key handle.
        byte[] pfx = created.Export(X509ContentType.Pfx);
        return new X509Certificate2(
            pfx,
            (string?)null,
            X509KeyStorageFlags.Exportable |
            X509KeyStorageFlags.MachineKeySet |
            X509KeyStorageFlags.PersistKeySet);
    }

    private static async Task<(
        TlsChatConnection Client,
        LoopbackServer Server)> ConnectAsync(
        X509Certificate2 certificate)
    {
        string pin = DevCertificatePinning
            .ComputeSha256Fingerprint(certificate);

        var server = new LoopbackServer(certificate);
        await server.StartAsync();

        // The client's TLS handshake blocks until the server side
        // accepts and authenticates, so both sides must run
        // concurrently.
        Task acceptTask = server.AcceptAndAuthenticateAsync(TestTimeout);

        var client = new TlsChatConnection(pin);
        await client.ConnectAsync("127.0.0.1", server.Port)
            .WaitAsync(TestTimeout);

        await acceptTask.WaitAsync(TestTimeout);

        return (client, server);
    }

    /// <summary>
    /// Minimal TLS loopback server: accepts one client, completes the
    /// TLS handshake, then reads/writes framed protocol messages on
    /// demand. All operations are timeout-bounded.
    /// </summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private SslStream? _stream;
        private TcpClient? _client;

        public int Port { get; private set; }

        public LoopbackServer(X509Certificate2 certificate)
        {
            _certificate = certificate;
            _listener = new TcpListener(IPAddress.Loopback, 0);
        }

        public Task StartAsync()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            return Task.CompletedTask;
        }

        public async Task AcceptAndAuthenticateAsync(
            TimeSpan timeout)
        {
            _client = await _listener.AcceptTcpClientAsync()
                .WaitAsync(timeout);

            var inner = _client.GetStream();
            var tls = new SslStream(inner, leaveInnerStreamOpen: false);

            await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    EnabledSslProtocols =
                        SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false
                }).WaitAsync(timeout);

            _stream = tls;
        }

        public async Task<ChatMessage> ReadNextMessageAsync(
            TimeSpan timeout)
        {
            ChatMessage? message = await MessageFraming.ReadAsync(
                _stream ?? throw new InvalidOperationException(
                    "Server not authenticated."),
                CancellationToken.None).WaitAsync(timeout);

            return message ?? throw new EndOfStreamException(
                "Loopback server closed before receiving a message.");
        }

        private async Task SendPayloadAsync(
            string type,
            string requestId,
            object payload,
            TimeSpan timeout)
        {
            await MessageFraming.WriteAsync(
                _stream ?? throw new InvalidOperationException(
                    "Server not authenticated."),
                ChatMessageExtensions.Create(type, requestId, payload),
                CancellationToken.None).WaitAsync(timeout);
        }

        /// <summary>Sends a groups.list_result echoing the request id
        /// (mirrors GroupsListHandler.SendResult).</summary>
        public Task SendGroupsListResultAsync(
            string requestId,
            bool success,
            TimeSpan timeout)
        {
            return SendPayloadAsync(
                MessageTypes.GroupsListResult,
                requestId,
                new Contracts.GroupsListResult(
                    success,
                    success ? "ok" : "unavailable",
                    success ? "Listed." : "Unavailable.",
                    success
                        ? new List<Contracts.GroupListItem>
                          {
                              new(34, "diag-imc-vis", "MEMBER",
                                  null, null)
                          }
                        : new List<Contracts.GroupListItem>()),
                timeout);
        }

        /// <summary>Sends a groups.members_result echoing the request
        /// id (mirrors GroupsMembersHandler.SendResult).</summary>
        public Task SendGroupsMembersResultAsync(
            string requestId,
            bool success,
            TimeSpan timeout)
        {
            return SendPayloadAsync(
                MessageTypes.GroupsMembersResult,
                requestId,
                new Contracts.GroupsMembersResult(
                    success,
                    success ? "ok" : "unavailable",
                    success ? "Members." : "Unavailable.",
                    success ? "diag-imc-vis" : "",
                    success
                        ? new List<Contracts.GroupMemberItem>
                          {
                              new("ima", "ima", "ADMIN", true),
                              new("imc", "imc", "MEMBER", true)
                          }
                        : new List<Contracts.GroupMemberItem>()),
                timeout);
        }

        /// <summary>Sends a groups.add_member_result echoing the
        /// request id (mirrors GroupsAddMemberHandler.SendResult).
        /// </summary>
        public Task SendGroupsAddMemberResultAsync(
            string requestId,
            bool success,
            TimeSpan timeout)
        {
            return SendPayloadAsync(
                MessageTypes.GroupsAddMemberResult,
                requestId,
                new Contracts.GroupsAddMemberResult(
                    success,
                    success
                        ? Contracts.GroupAddMemberStatus.Ok
                        : Contracts.GroupAddMemberStatus.Unavailable,
                    success ? "Member added." : "Unavailable.",
                    34,
                    "imc"),
                timeout);
        }

        /// <summary>Sends a private.unread_count_result echoing the
        /// request id (mirrors the shared mark-read / unread-count
        /// response type).</summary>
        public Task SendUnreadCountResultAsync(
            string requestId,
            long? unreadCount,
            TimeSpan timeout)
        {
            return SendPayloadAsync(
                MessageTypes.PrivateUnreadCountResult,
                requestId,
                new Contracts.UnreadCountResult(
                    true,
                    Contracts.UnreadStatus.Ok,
                    "Ok.",
                    unreadCount),
                timeout);
        }

        /// <summary>Sends an unsolicited push event with a random
        /// request id (mirrors the server's push path).</summary>
        public Task SendPushAsync(string type, TimeSpan timeout)
        {
            return SendPayloadAsync(
                type,
                Guid.NewGuid().ToString("N"),
                new Dictionary<string, object>
                {
                    ["conversationId"] = 34,
                    ["senderUsername"] = "ima",
                    ["text"] = "push"
                },
                timeout);
        }

        public async ValueTask DisposeAsync()
        {
            _stream?.Dispose();
            _client?.Dispose();
            _listener.Stop();
            await Task.CompletedTask;
        }
    }
}
