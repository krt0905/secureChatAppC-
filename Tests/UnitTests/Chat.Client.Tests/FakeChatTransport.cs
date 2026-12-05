using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Tests;

/// <summary>
/// In-memory IChatTransport fake. No sockets, no TLS, no database.
/// Simulates a server: AuthenticateAsync is answered by pushing an
/// auth.result into the receive channel; SendAsync records frames.
/// </summary>
internal sealed class FakeChatTransport : IChatTransport
{
    private readonly Channel<ChatMessage> _incoming =
        Channel.CreateUnbounded<ChatMessage>();

    private readonly TaskCompletionSource _disconnectSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<ChatMessage> Sent { get; } = new();

    public ConcurrentDictionary<string, string> RegisteredUsers { get; } = new();

    public bool FailAuthentication { get; set; }

    public bool IsConnected { get; private set; }

    public event Action<ChatMessage>? MessageReceived;
    public event Action? Disconnected;

    public Task ConnectAsync(
        string host,
        int port = 5000,
        CancellationToken cancellationToken = default)
    {
        IsConnected = true;
        return Task.CompletedTask;
    }

    public async Task<AuthResponse> AuthenticateAsync(
        string requestType,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            requestType, new { username, password });

        Sent.Add(request);

        bool success = !FailAuthentication &&
            (requestType == "auth.register"
                ? RegisteredUsers.TryAdd(username, password)
                : RegisteredUsers.TryGetValue(username, out string? stored) &&
                  stored == password);

        // Simulate the server pushing auth.result back.
        ChatMessage result = ChatPayload.Create(
            "auth.result",
            new
            {
                success,
                code = success ? "authenticated" : "invalid_credentials",
                message = success ? "Login successful." : "Denied.",
                username
            });

        await _incoming.Writer.WriteAsync(result, cancellationToken);

        return new AuthResponse(
            success,
            success ? "authenticated" : "invalid_credentials",
            success ? "Login successful." : "Denied.",
            username);
    }

    public Task SendAsync(
        ChatMessage message,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected.");

        Sent.Add(message);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Simulates the server answering auth.logout. Records the request
    /// and pushes an auth.result correlated by RequestId.
    /// </summary>
    public bool FailLogout { get; set; }

    public async Task<AuthResponse> LogoutAsync(
        CancellationToken cancellationToken = default)
    {
        string requestId = Guid.NewGuid().ToString("N");

        var request = new ChatMessage
        {
            Type = "auth.logout",
            RequestId = requestId,
            Payload = JsonSerializer.SerializeToElement(new { })
        };

        Sent.Add(request);

        bool success = !FailLogout && IsConnected;

        // Simulate the server pushing auth.result back.
        ChatMessage result = ChatPayload.Create(
            "auth.result",
            new
            {
                success,
                code = success ? "logged_out" : "not_authenticated",
                message = success ? "Logout successful." : "Authentication required.",
                username = (string?)null
            });

        await _incoming.Writer.WriteAsync(result, cancellationToken);

        return new AuthResponse(
            success,
            success ? "logged_out" : "not_authenticated",
            success ? "Logout successful." : "Authentication required.",
            null);
    }

    /// <summary>Simulates the server pushing a message to the client.</summary>
    public void SimulateIncoming(ChatMessage message)
    {
        MessageReceived?.Invoke(message);
    }

    // ------------------------------------------------------------------
    // M3-T3: profile request simulation
    // ------------------------------------------------------------------

    /// <summary>Display names the fake "server" knows about, keyed by username.</summary>
    public ConcurrentDictionary<string, string> DisplayNames { get; } = new();

    /// <summary>When true, profile requests fail with "unauthorized".</summary>
    public bool FailProfileRequests { get; set; }

    public Task<Contracts.UsersProfileResult> GetProfileAsync(
        string? username,
        CancellationToken cancellationToken = default)
    {
        if (FailProfileRequests)
        {
            return Task.FromResult(new Contracts.UsersProfileResult(
                false, "unauthorized", "Authentication required.",
                null, null, null, null));
        }

        string? name = null;
        bool found = username is not null &&
            DisplayNames.TryGetValue(username, out name);

        return Task.FromResult(new Contracts.UsersProfileResult(
            found,
            found ? "ok" : "not_found",
            found ? "Profile loaded." : "Profile not found.",
            username,
            found ? name : null,
            null,
            null));
    }

    public Task<Contracts.UsersProfileResult> UpdateDisplayNameAsync(
        string displayName,
        CancellationToken cancellationToken = default)
    {
        if (FailProfileRequests)
        {
            return Task.FromResult(new Contracts.UsersProfileResult(
                false, "unauthorized", "Authentication required.",
                null, null, null, null));
        }

        DisplayNames["self"] = displayName;

        return Task.FromResult(new Contracts.UsersProfileResult(
            true, "updated", "Display name updated.",
            "self", displayName, null, null));
    }

    /// <summary>Simulates a connection drop.</summary>
    public void SimulateDisconnect()
    {
        IsConnected = false;
        Disconnected?.Invoke();
        _disconnectSignal.TrySetResult();
    }

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }
}
