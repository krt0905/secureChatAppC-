
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Files;
using Chat.Server.FileTransfer;
using Chat.Server.Handlers;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

const int port = 5000;

// M3-T4.1: the transfer port is configurable (CHATAPP_TRANSFER_PORT);
// the same value is advertised to clients in avatar token results.
int fileTransferPort =
    int.TryParse(
        Environment.GetEnvironmentVariable("CHATAPP_TRANSFER_PORT"),
        out int configuredPort) &&
    configuredPort is > 0 and <= 65535
        ? configuredPort
        : FileTransferLimits.DefaultTransferPort;

string dbConnection =
    Environment.GetEnvironmentVariable("CHATAPP_DB")
    ?? throw new InvalidOperationException(
        "Missing CHATAPP_DB environment variable.");

string pfxPath =
    Environment.GetEnvironmentVariable("CHATAPP_PFX_PATH")
    ?? throw new InvalidOperationException(
        "Missing CHATAPP_PFX_PATH environment variable.");

string pfxPassword =
    Environment.GetEnvironmentVariable("CHATAPP_PFX_PASSWORD")
    ?? throw new InvalidOperationException(
        "Missing CHATAPP_PFX_PASSWORD environment variable.");

using var certificate = new X509Certificate2(
    pfxPath,
    pfxPassword,
    X509KeyStorageFlags.UserKeySet);

var services = new ServiceCollection()
    .AddServerServices(dbConnection);

await using var serviceProvider = services.BuildServiceProvider();

var accounts = serviceProvider.GetRequiredService<IAccountRepository>();
var hub = serviceProvider.GetRequiredService<ChatHub>();
var dispatcher = serviceProvider.GetRequiredService<MessageDispatcher>();
var sessions = serviceProvider.GetRequiredService<SessionManager>();
var transferServer = serviceProvider.GetRequiredService<FileTransferServer>();
var attachmentServer = serviceProvider.GetRequiredService<AttachmentTransferServer>();
var attachmentStorage = serviceProvider.GetRequiredService<IAttachmentStorage>();
var orphanReconciler = serviceProvider.GetRequiredService<AttachmentOrphanReconciler>();
var messageRepository = serviceProvider.GetRequiredService<IMessageRepository>();

using var shutdown = new CancellationTokenSource();
using var listener = new TcpListener(IPAddress.Any, port);
using var fileListener = new TcpListener(IPAddress.Any, fileTransferPort);

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
    listener.Stop();
    fileListener.Stop();
};

listener.Start();
Console.WriteLine($"[SERVER] Listening on port {port} (TLS required)");

// M6-T2d-2 startup reconciliation (D8): sweep stale staging files
// BEFORE accepting connections. Cleanup failures are logged and
// never prevent startup.
try
{
    int stagingRemoved = await attachmentStorage.CleanupStaleStagingAsync(
        TimeSpan.FromHours(24),
        (path, ex) => Console.WriteLine($"[CLEANUP] {path}: {ex.Message}"),
        shutdown.Token);

    if (stagingRemoved > 0)
    {
        Console.WriteLine($"[CLEANUP] Removed {stagingRemoved} stale staging file(s).");
    }
}
catch (Exception ex)
{
    Console.WriteLine($"[CLEANUP] Staging sweep failed: {ex.Message}");
}

// M6 review finding 2: STARTUP-ONLY orphan reconciliation for
// promoted files without committed metadata. FAIL CLOSED: when the
// database is unavailable the sweep deletes NOTHING (the exception
// is logged and startup continues — the sweep is retried at the
// next startup; no periodic cleanup is introduced).
try
{
    int orphansRemoved = await orphanReconciler.ReconcileAsync(
        cancellationToken: shutdown.Token);

    if (orphansRemoved > 0)
    {
        Console.WriteLine($"[CLEANUP] Removed {orphansRemoved} orphaned attachment file(s).");
    }
}
catch (Exception ex)
{
    // Fail closed: metadata state unknown → nothing was deleted.
    Console.WriteLine($"[CLEANUP] Orphan reconciliation skipped (database unavailable): {ex.Message}");
}

// M3-T4: dedicated TLS endpoint for binary file transfers (avatars).
// Binary image data never travels through the JSON chat channel.
// M6-T2d-2: the SAME port now also serves streaming attachment
// transfers — the listener routes by the kind frame after the TLS
// handshake (avatar kinds keep the 30 s whole-connection cap;
// attachment kinds get the attachment server's own control/idle/total
// budgets).
_ = FileTransferListener.RunAsync(
    fileListener, certificate, transferServer, attachmentServer,
    shutdown.Token);
Console.WriteLine($"[SERVER] File transfer listening on port {fileTransferPort} (TLS required; avatars + attachments)");

try
{
    while (!shutdown.IsCancellationRequested)
    {
        TcpClient client;

        try
        {
            client = await listener.AcceptTcpClientAsync(shutdown.Token);
        }
        catch (OperationCanceledException)
        {
            break;
        }
        catch (SocketException) when (shutdown.IsCancellationRequested)
        {
            break;
        }

        _ = HandleClientAsync(
            client, certificate, dispatcher, hub, sessions, shutdown.Token);
    }
}
catch (ObjectDisposedException) when (shutdown.IsCancellationRequested)
{
}
finally
{
    listener.Stop();
    if (accounts is IAsyncDisposable disposable)
    {
        await disposable.DisposeAsync();
    }
}

Console.WriteLine("[SERVER] Stopped.");

static async Task HandleClientAsync(
    TcpClient client,
    X509Certificate2 certificate,
    MessageDispatcher dispatcher,
    ChatHub hub,
    SessionManager sessions,
    CancellationToken serverToken)
{
    string endpoint =
        client.Client.RemoteEndPoint?.ToString() ?? "unknown";

    using var connectionCts =
        CancellationTokenSource.CreateLinkedTokenSource(serverToken);

    ClientSession? session = null;
    SslStream? tlsStream = null;
    Task? sendTask = null;

    Console.WriteLine($"[CONNECT] {endpoint}");

    try
    {
        tlsStream = new SslStream(
            client.GetStream(),
            leaveInnerStreamOpen: false);

        await tlsStream.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols =
                    SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificateRequired = false
            },
            connectionCts.Token);

        // Chỉ tạo session sau khi TLS handshake thành công.
        session = new ClientSession(client, tlsStream);
        tlsStream = null; // session hiện quản lý stream này.

        sendTask = session.SendLoopAsync(connectionCts.Token);

        var context = new MessageContext(session, connectionCts.Token);

        while (!connectionCts.IsCancellationRequested)
        {
            ChatMessage? message = await MessageFraming.ReadAsync(
                session.Stream, connectionCts.Token);

            if (message is null)
                break;

            // Dispatcher xử lý: version gate, auth, chat, history.
            // Unknown message types fall through to the auth check below,
            // preserving the legacy "Authentication required." response.
            await dispatcher.DispatchAsync(context, message);
        }
    }
    catch (OperationCanceledException)
    {
        // Server dừng hoặc kết nối bị hủy.
    }
    catch (AuthenticationException ex)
    {
        Console.WriteLine(
            $"[TLS ERROR] {client.Client.RemoteEndPoint}");

        Console.WriteLine(ex.ToString());
    }
    catch (InvalidDataException ex)
    {
        Console.WriteLine(
            $"[PROTOCOL ERROR] {endpoint}: {ex.Message}");
    }
    catch (JsonException)
    {
        Console.WriteLine($"[JSON ERROR] Invalid JSON from {endpoint}");
    }
    catch (IOException)
    {
        Console.WriteLine($"[IO] Connection ended: {endpoint}");
    }
    catch (SocketException)
    {
        Console.WriteLine($"[SOCKET] Connection ended: {endpoint}");
    }
    catch (ObjectDisposedException)
    {
        // Kết nối đã được đóng.
    }
    /*  catch (Exception ex)
      {
          // Không log payload hoặc mật khẩu.
          Console.WriteLine(
              $"[CLIENT ERROR] {endpoint}: {ex.GetType().Name}");
      }*/


    catch (Exception ex)
    {
        Console.WriteLine(
            $"[CLIENT ERROR] {endpoint}: {ex}");
    }

    finally
    {
        if (session is not null)
        {
            string? username = session.AuthenticatedUsername;

            // Chỉ phát hiện offline khi phiên này vẫn là phiên hoạt động
            // của tài khoản; nếu đã bị thay thế bởi đăng nhập mới thì
            // presence của tài khoản không đổi.
            if (username is not null &&
                sessions.IsActive(session, username) &&
                hub.Leave(session))
            {
                sessions.Remove(session, username);

                Console.WriteLine($"[OFFLINE] {username}");

                hub.Broadcast(ChatMessageExtensions.Create(
                    MessageTypes.PresenceChanged,
                    "",
                    new { username, online = false }));
            }
            connectionCts.Cancel();
            session.CompleteSending();
            session.Dispose();

            if (sendTask is not null)
            {
                try
                {
                    await sendTask;
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }
        }
        else
        {
            // TLS handshake thất bại trước khi tạo session.
            tlsStream?.Dispose();
            client.Dispose();
        }

        Console.WriteLine($"[DISCONNECT] {endpoint}");
    }
}
