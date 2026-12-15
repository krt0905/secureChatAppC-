using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Chat.Protocol;
using Chat.Server.Core.Files;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.FileTransfer;

/// <summary>
/// Dedicated TLS endpoint for binary file transfers (M3-T4).
///
/// Architecture (requirement 2/3): avatar bytes NEVER travel through
/// the JSON chat channel (1 MiB framing cap, text-only payloads).
/// Instead the client opens a SECOND TLS connection to this listener
/// and authenticates with a single-use transfer token issued on the
/// main connection by <see cref="Handlers.AvatarTokenMessageHandler"/>.
///
/// Wire protocol (see FileTransferFraming):
///   client → server: 4-byte BE length + token bytes (UTF-8)
///   server → client: 1 status byte (0 = ok, 1 = rejected)
///   upload:   client → server: 4-byte BE length + image bytes
///   download: server → client: 4-byte BE length + image bytes
/// then the connection is closed. One token = one transfer.
///
/// Upload flow (requirements 4-10): token redemption → size cap →
/// magic-byte format validation → temp-then-move storage → DB update
/// (avatar_path only after successful storage) → old file deleted
/// after the swap. Any failure before the DB update leaves the
/// previous avatar untouched.
/// </summary>
public sealed class FileTransferServer
{
    private readonly IFileTransferTokenService _tokens;
    private readonly IFileStorage _storage;
    private readonly IUserProfileRepository _profiles;
    private readonly ILogger<FileTransferServer> _logger;

    public FileTransferServer(
        IFileTransferTokenService tokens,
        IFileStorage storage,
        IUserProfileRepository profiles,
        ILogger<FileTransferServer> logger)
    {
        _tokens = tokens;
        _storage = storage;
        _profiles = profiles;
        _logger = logger;
    }

    /// <summary>
    /// Handles one authenticated file-transfer connection end to end.
    /// The TLS handshake must already be complete; the stream is owned
    /// by the caller (server.cs), which disposes it. M6-T2d-2: the
    /// parameter is widened from SslStream to Stream so the kind-routing
    /// listener can replay the peeked token/kind frames through a
    /// prefix stream.
    /// </summary>
    public async Task HandleConnectionAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        // 1. Read the transfer token (length-prefixed, small cap).
        int? tokenLength = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: 256, cancellationToken);

        if (tokenLength is null)
            return;

        byte[] tokenBytes = await FileTransferFraming.ReadPayloadAsync(
            stream, tokenLength.Value, cancellationToken);

        string token = System.Text.Encoding.UTF8.GetString(tokenBytes);

        // 2. Read the requested kind ("upload"/"download").
        int? kindLength = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: 16, cancellationToken);

        if (kindLength is null)
            return;

        byte[] kindBytes = await FileTransferFraming.ReadPayloadAsync(
            stream, kindLength.Value, cancellationToken);

        string kind = System.Text.Encoding.UTF8.GetString(kindBytes);

        // 3. Single-use redemption: unknown/expired/reused/wrong-kind
        //    tokens are all rejected identically.
        FileTransferTicket? ticket = _tokens.Redeem(token, kind);

        if (ticket is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogWarning(
                "File transfer rejected: invalid or expired token ({Kind}).",
                kind);
            return;
        }

        // Redemption succeeded. For uploads the client waits for this
        // byte before sending the payload, so it MUST be written
        // before any further read (otherwise both sides block: server
        // waits for payload, client for status). For downloads the
        // availability status sent by HandleDownloadAsync is the first
        // response byte, so no extra byte is written here.
        if (kind == FileTransferTokenService.KindUpload)
        {
            await WriteStatusAsync(stream, rejected: false, cancellationToken);
            await HandleUploadAsync(stream, ticket, cancellationToken);
        }
        else
        {
            await HandleDownloadAsync(stream, ticket, cancellationToken);
        }
    }

    private async Task HandleUploadAsync(
        Stream stream,
        FileTransferTicket ticket,
        CancellationToken cancellationToken)
    {
        // 4. Read the payload with the avatar size cap. Oversized
        //    headers are rejected by the framing layer before any
        //    allocation; the rejection is reported explicitly with a
        //    status byte so the peer never waits for a silent close.
        int? length;

        try
        {
            length = await FileTransferFraming.ReadHeaderAsync(
                stream, FileTransferLimits.MaxAvatarBytes, cancellationToken);
        }
        catch (InvalidDataException)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Avatar upload rejected for {Username}: invalid transfer size.",
                ticket.Username);
            return;
        }

        if (length is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            return;
        }

        byte[] content = await FileTransferFraming.ReadPayloadAsync(
            stream, length.Value, cancellationToken);

        // 5. Validate + store (temp-then-move; throws
        //    FileValidationException for bad format/size).
        StoredFile stored;

        try
        {
            stored = await _storage.SaveAsync(content, cancellationToken);
        }
        catch (FileValidationException ex)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Avatar upload rejected for {Username}: {Code}.",
                ticket.Username, ex.ErrorCode);
            return;
        }

        // 6. Persist the reference ONLY after successful storage.
        var profile = await _profiles.GetByUsernameAsync(
            ticket.Username, cancellationToken);

        if (profile is null)
        {
            // Orphan file cleanup: the account vanished between token
            // issue and upload completion.
            await _storage.DeleteAsync(stored.StorageName, cancellationToken);
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            return;
        }

        (bool updated, string? previous) =
            await _profiles.UpdateAvatarPathAsync(
                profile.UserId, stored.StorageName, cancellationToken);

        if (!updated)
        {
            await _storage.DeleteAsync(stored.StorageName, cancellationToken);
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            return;
        }

        // 7. Swap succeeded: now delete the previous avatar file.
        if (previous is not null)
        {
            try
            {
                await _storage.DeleteAsync(previous, cancellationToken);
            }
            catch (ArgumentException)
            {
                // Legacy/foreign value in avatar_path; leave it alone.
            }
        }

        await WriteStatusAsync(stream, rejected: false, cancellationToken);

        _logger.LogInformation(
            "Avatar stored for {Username} as {StorageName} ({Bytes} bytes).",
            ticket.Username, stored.StorageName, stored.SizeBytes);
    }

    private async Task HandleDownloadAsync(
        Stream stream,
        FileTransferTicket ticket,
        CancellationToken cancellationToken)
    {
        var profile = await _profiles.GetByUsernameAsync(
            ticket.Username, cancellationToken);

        byte[]? content = null;
        string contentType = AvatarContentTypes.Png;

        if (profile?.AvatarPath is not null)
        {
            try
            {
                var loaded = await _storage.LoadAsync(
                    profile.AvatarPath, cancellationToken);

                if (loaded is not null)
                {
                    content = loaded.Value.Content;
                    contentType = loaded.Value.ContentType;
                }
            }
            catch (ArgumentException)
            {
                // Invalid stored reference: treat as "no avatar".
            }
        }

        if (content is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            return;
        }

        // Avatar available: final ok, then content type + raw bytes.
        await WriteStatusAsync(stream, rejected: false, cancellationToken);

        // Send content type (length-prefixed) then the raw bytes.
        byte[] typeBytes = System.Text.Encoding.UTF8.GetBytes(contentType);
        await FileTransferFraming.WriteTransferAsync(
            stream, typeBytes, cancellationToken);
        await FileTransferFraming.WriteTransferAsync(
            stream, content, cancellationToken);

        _logger.LogDebug(
            "Avatar downloaded for {Username} ({Bytes} bytes).",
            ticket.Username, content.LongLength);
    }

    private static async Task WriteStatusAsync(
        Stream stream,
        bool rejected,
        CancellationToken cancellationToken)
    {
        byte[] status = [(byte)(rejected ? 1 : 0)];
        await stream.WriteAsync(status, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}

/// <summary>
/// TCP listener loop for <see cref="FileTransferServer"/>. Kept as a
/// separate small class so server.cs stays a thin composition root and
/// the transfer loop can be unit-tested without the main listener.
/// </summary>
public static class FileTransferListener
{
    /// <summary>
    /// Runs the accept loop until cancellation. Each accepted connection
    /// gets its own TLS handshake (same certificate as the main
    /// listener) and is then handed to
    /// <see cref="FileTransferServer.HandleConnectionAsync"/>. A failing
    /// connection is logged and discarded; the loop keeps running.
    /// </summary>
    public static async Task RunAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        FileTransferServer transferServer,
        CancellationToken cancellationToken)
    {
        listener.Start();

        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            _ = HandleClientAsync(client, certificate, transferServer, cancellationToken);
        }

        listener.Stop();
    }

    /// <summary>
    /// M6-T2d-2: dual-server accept loop. The SAME port serves avatar
    /// transfers (kinds "upload"/"download") and streaming attachment
    /// transfers (kinds "attachment_upload"/"attachment_download").
    /// Routing happens AFTER the TLS handshake by peeking the kind
    /// frame — the token frame is read first and forwarded untouched,
    /// so neither server's framing contract changes.
    ///
    /// TIMEOUT POLICY (D4): the 30-second whole-connection cap of the
    /// avatar path applies ONLY to avatar connections. An attachment
    /// connection gets a 30-second TLS-handshake budget and then hands
    /// the stream to <see cref="AttachmentTransferServer"/>, which
    /// manages its own control/idle/total budgets — a 100 MiB upload
    /// must not be killed by the avatar connection cap.
    /// </summary>
    public static async Task RunAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        FileTransferServer transferServer,
        AttachmentTransferServer attachmentServer,
        CancellationToken cancellationToken)
    {
        listener.Start();

        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            _ = HandleRoutedClientAsync(
                client, certificate, transferServer, attachmentServer,
                cancellationToken);
        }

        listener.Stop();
    }

    /// <summary>
    /// TLS handshake + kind-frame routing for the dual-server port.
    /// The token frame is read here (bounded, 256 bytes) and the kind
    /// frame (bounded, 32 bytes) decides which server continues the
    /// connection. The token bytes are passed through verbatim.
    /// </summary>
    private static async Task HandleRoutedClientAsync(
        TcpClient client,
        X509Certificate2 certificate,
        FileTransferServer transferServer,
        AttachmentTransferServer attachmentServer,
        CancellationToken serverToken)
    {
        using TcpClient ownedClient = client;

        SslStream? stream = null;

        try
        {
            stream = new SslStream(
                client.GetStream(),
                leaveInnerStreamOpen: false);

            // TLS handshake budget: 30 s (same as the avatar path).
            using var handshakeCts =
                CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(30));

            await stream.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols =
                        SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false
                },
                handshakeCts.Token);

            // Peek the token frame (length-prefixed, ≤256 bytes) and
            // the kind frame (≤32 bytes) WITHOUT consuming semantics
            // changing for either server: both expect exactly these
            // two frames at the start of HandleConnectionAsync. The
            // frames are read here and replayed through a simple
            // in-memory prefix stream so each server's framing code
            // stays untouched.
            //
            // POST-M6 Bug 2/5 fix: ReadFrameAsync returns the COMPLETE
            // frame (4-byte big-endian length header + payload) so the
            // replayed prefix is byte-identical to what the client
            // sent. Replaying payloads only would make the downstream
            // framing layer misread the first 4 payload bytes as a
            // length header and reject every transfer.
            byte[] tokenFrame = await ReadFrameAsync(
                stream, maxPayloadBytes: 256, handshakeCts.Token);
            byte[] kindFrame = await ReadFrameAsync(
                stream, maxPayloadBytes: 32, handshakeCts.Token);

            // An empty frame means clean EOF before a complete frame;
            // hand the (short) prefix to the avatar server so its own
            // framing layer reports the failure consistently.
            string kind = kindFrame.Length >= 4
                ? System.Text.Encoding.UTF8.GetString(kindFrame[4..])
                : string.Empty;

            bool isAttachment =
                kind == AttachmentTransferServer.KindAttachmentUpload ||
                kind == AttachmentTransferServer.KindAttachmentDownload;

            // The prefix stream replays the two frames followed by the
            // live TLS stream. Disposal: the prefix stream wraps the
            // SslStream with leaveOpen: true; the SslStream is disposed
            // below (the avatar path's HandleClientAsync owns its own
            // stream, so only the attachment path shares this one).
            await using var replay = new PrefixStream(
                [tokenFrame, kindFrame], stream, leaveOpen: true);

            if (isAttachment)
            {
                // NO whole-connection cap: the attachment server
                // enforces its own control (30 s), idle (60 s) and
                // total (75 min) budgets (D4).
                await attachmentServer.HandleConnectionAsync(
                    replay, serverToken);
            }
            else
            {
                // Avatar path keeps its 30-second whole-connection cap.
                using var timeoutCts =
                    CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

                await transferServer.HandleConnectionAsync(
                    replay, timeoutCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (AuthenticationException)
        {
            // TLS handshake failure: connection discarded.
        }
        catch (IOException)
        {
            // Peer disconnected mid-transfer.
        }
        catch (SocketException)
        {
        }
        catch (InvalidDataException)
        {
            // Malformed transfer framing.
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            // The replay stream is left open (leaveOpen: true) so the
            // server handlers never race a dispose mid-read; the
            // SslStream (and the inner network stream) is disposed
            // exactly once here, after the handler returns.
            await stream.DisposeAsync();
        }
    }

    /// <summary>
    /// Reads one length-prefixed frame and returns the COMPLETE frame:
    /// the 4-byte big-endian payload length header followed by the
    /// payload. The header is included so the frame can be replayed
    /// verbatim through <see cref="PrefixStream"/> (POST-M6 Bug 2/5
    /// fix). Throws <see cref="InvalidDataException"/> on an oversized
    /// or malformed header; returns an empty array on clean EOF.
    /// </summary>
    private static async Task<byte[]> ReadFrameAsync(
        Stream stream,
        int maxPayloadBytes,
        CancellationToken cancellationToken)
    {
        byte[] header = new byte[4];

        int read = 0;

        while (read < 4)
        {
            int chunk = await stream.ReadAsync(
                header.AsMemory(read, 4 - read), cancellationToken);

            if (chunk == 0)
            {
                // Clean EOF before a complete header.
                return [];
            }

            read += chunk;
        }

        int length = (header[0] << 24) | (header[1] << 16) |
                     (header[2] << 8) | header[3];

        if (length < 0 || length > maxPayloadBytes)
        {
            throw new InvalidDataException(
                "Transfer frame exceeds the allowed size.");
        }

        byte[] payload = new byte[length];
        read = 0;

        while (read < length)
        {
            int chunk = await stream.ReadAsync(
                payload.AsMemory(read, length - read), cancellationToken);

            if (chunk == 0)
            {
                throw new EndOfStreamException(
                    "Peer disconnected inside a transfer frame.");
            }

            read += chunk;
        }

        // Reassemble header + payload so the frame replays verbatim.
        byte[] frame = new byte[4 + length];
        header.CopyTo(frame, 0);
        payload.CopyTo(frame, 4);
        return frame;
    }

    private static async Task HandleClientAsync(
        TcpClient client,
        X509Certificate2 certificate,
        FileTransferServer transferServer,
        CancellationToken serverToken)
    {
        using TcpClient ownedClient = client;

        try
        {
            await using var stream = new SslStream(
                client.GetStream(),
                leaveInnerStreamOpen: false);

            using var timeoutCts =
                CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            await stream.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols =
                        SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false
                },
                timeoutCts.Token);

            await transferServer.HandleConnectionAsync(
                stream, timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (AuthenticationException)
        {
            // TLS handshake failure: connection discarded.
        }
        catch (IOException)
        {
            // Peer disconnected mid-transfer.
        }
        catch (SocketException)
        {
        }
        catch (InvalidDataException)
        {
            // Malformed transfer framing.
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

/// <summary>
/// Read/write stream that first replays a fixed set of buffered
/// frames and then delegates to the live inner stream (M6-T2d-2
/// kind-routing). Reads never buffer beyond the replayed prefix;
/// writes always go straight to the inner stream. Used so the avatar
/// and attachment servers keep their existing framing code unchanged
/// while the listener peeks the kind frame.
/// </summary>
internal sealed class PrefixStream : Stream
{
    private readonly byte[][] _frames;
    private readonly Stream _inner;
    private readonly bool _leaveOpen;

    private int _frameIndex;
    private int _offsetInFrame;

    public PrefixStream(
        byte[][] frames,
        Stream inner,
        bool leaveOpen)
    {
        _frames = frames;
        _inner = inner;
        _leaveOpen = leaveOpen;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadCore(buffer.AsMemory(offset, count));

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken = default)
        => await ReadCoreAsync(buffer, cancellationToken);

    private int ReadCore(Memory<byte> buffer)
        => ReadCoreAsync(buffer, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

    private async ValueTask<int> ReadCoreAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        // Replay the buffered frames first.
        while (_frameIndex < _frames.Length)
        {
            byte[] frame = _frames[_frameIndex];

            if (_offsetInFrame < frame.Length)
            {
                int count = Math.Min(buffer.Length, frame.Length - _offsetInFrame);

                if (count == 0)
                    return 0;

                frame.AsMemory(_offsetInFrame, count)
                    .CopyTo(buffer[..count]);

                _offsetInFrame += count;

                if (_offsetInFrame == frame.Length)
                {
                    _frameIndex++;
                    _offsetInFrame = 0;
                }

                return count;
            }

            _frameIndex++;
        }

        // Prefix exhausted — delegate to the live stream.
        return await _inner.ReadAsync(buffer, cancellationToken);
    }

    public override void Write(byte[] buffer, int offset, int count)
        => _inner.Write(buffer, offset, count);

    public override async Task WriteAsync(
        byte[] buffer, int offset, int count,
        CancellationToken cancellationToken = default)
        => await _inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
        => await _inner.WriteAsync(buffer, cancellationToken);

    public override void Flush() => _inner.Flush();

    public override async Task FlushAsync(CancellationToken cancellationToken)
        => await _inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value)
        => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_leaveOpen)
        {
            await _inner.DisposeAsync();
        }

        await base.DisposeAsync();
    }
}
