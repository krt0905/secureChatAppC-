using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Chat.Protocol;

namespace Chat.Client.Infrastructure;

/// <summary>
/// Client side of the dedicated file-transfer TLS connection (M3-T4).
///
/// One instance = one transfer: connect, authenticate with a
/// single-use token, transfer, dispose. The connection is deliberately
/// short-lived; there is no persistent file channel in P0.
///
/// Wire protocol (mirrors Chat.Server FileTransferServer):
///   client → server: 4-byte BE length + token bytes (UTF-8)
///                    4-byte BE length + kind bytes ("upload"/"download")
///   server → client: 1 status byte (0 = ok, 1 = rejected)
///   upload:   client → server: 4-byte BE length + image bytes
///   download: server → client: 4-byte BE length + content type,
///                              4-byte BE length + image bytes
///
/// TLS policy is identical to TlsChatConnection: TLS 1.2/1.3 only,
/// OS certificate validation, optional dev-only pinning. No bypass.
/// </summary>
public sealed class FileTransferClient : IAsyncDisposable
{
    private readonly TcpClient _client = new();
    private readonly string? _pinnedFingerprint;

    private SslStream? _tlsStream;
    private bool _disposed;

    public FileTransferClient(string? pinnedFingerprint)
    {
        _pinnedFingerprint = pinnedFingerprint;
    }

    public async Task ConnectAsync(
        string host,
        int port,
        CancellationToken cancellationToken = default,
        string? tlsHost = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _client.ConnectAsync(host, port, cancellationToken);

        // LAN deployment: tlsHost lets the TLS TargetHost (and the
        // certificate hostname check) use a DNS name while the TCP
        // dial targets an IP. When omitted, both use the dialed host.
        string tlsTargetHost = tlsHost ?? host;

        DevCertificatePinning? pinning = string.IsNullOrWhiteSpace(_pinnedFingerprint)
            ? null
            : new DevCertificatePinning(
                expectedHost: tlsTargetHost,
                expectedFingerprint: _pinnedFingerprint);

        var tls = new SslStream(
            _client.GetStream(),
            leaveInnerStreamOpen: false);

        try
        {
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = tlsTargetHost,
                    EnabledSslProtocols =
                        SslProtocols.Tls12 | SslProtocols.Tls13,
                    RemoteCertificateValidationCallback =
                        pinning is null
                            ? null
                            : (sender, cert, chain, errors) =>
                                pinning.Validate(cert, tlsTargetHost, errors)
                                    == CertificatePinResult.Accepted
                },
                cancellationToken);

            _tlsStream = tls;
        }
        catch
        {
            tls.Dispose();
            _client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Authenticates with the token and uploads the content.
    /// Returns false when the server rejected the token or the file.
    /// </summary>
    public async Task<bool> UploadAsync(
        string transferToken,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        SslStream stream = RequireStream();

        await SendHandshakeAsync(
            stream, transferToken, "upload", cancellationToken);

        if (!await ReadStatusAsync(stream, cancellationToken))
            return false;

        if (content.Length == 0 ||
            content.LongLength > FileTransferLimits.MaxAvatarBytes)
        {
            throw new ArgumentException(
                "Avatar content exceeds the allowed size.",
                nameof(content));
        }

        await FileTransferFraming.WriteTransferAsync(
            stream, content, cancellationToken);

        // Server confirms storage + DB update.
        return await ReadStatusAsync(stream, cancellationToken);
    }

    /// <summary>
    /// Authenticates with the token and downloads the avatar.
    /// Returns null when the server has no avatar for the user.
    /// </summary>
    public async Task<(byte[] Content, string ContentType)?> DownloadAsync(
        string transferToken,
        CancellationToken cancellationToken = default)
    {
        SslStream stream = RequireStream();

        await SendHandshakeAsync(
            stream, transferToken, "download", cancellationToken);

        if (!await ReadStatusAsync(stream, cancellationToken))
            return null;

        int? typeLength = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: 64, cancellationToken);

        if (typeLength is null)
            throw new EndOfStreamException(
                "Server closed the connection before the avatar.");

        byte[] typeBytes = await FileTransferFraming.ReadPayloadAsync(
            stream, typeLength.Value, cancellationToken);

        int? contentLength = await FileTransferFraming.ReadHeaderAsync(
            stream, FileTransferLimits.MaxTransferBytes, cancellationToken);

        if (contentLength is null)
            throw new EndOfStreamException(
                "Server closed the connection before the avatar.");

        byte[] content = await FileTransferFraming.ReadPayloadAsync(
            stream, contentLength.Value, cancellationToken);

        return (content, Encoding.UTF8.GetString(typeBytes));
    }

    /// <summary>
    /// Streaming attachment upload (M6-T2c, D2/D3): authenticates with
    /// the token, then streams EXACTLY <paramref name="length"/> bytes
    /// from <paramref name="source"/> to the server in 64 KB chunks.
    /// Memory use is bounded by the copy buffer — never the payload
    /// size. The source must provide exactly <paramref name="length"/>
    /// bytes; a short source throws
    /// <see cref="EndOfStreamException"/> before the final status is
    /// read, so a truncated upload can never be reported as stored.
    /// Returns false when the server rejected the token or the file.
    /// <para>R7-02: <paramref name="progress"/> receives the cumulative
    /// count of bytes WRITTEN TO THE NETWORK STREAM after every chunk —
    /// real transfer activity, not a timer. Bytes sent ≠ persisted:
    /// the caller must still wait for the server's final status before
    /// reporting success.</para>
    /// </summary>
    public async Task<bool> UploadStreamAsync(
        string transferToken,
        Stream source,
        long length,
        CancellationToken cancellationToken = default,
        IProgress<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead)
            throw new ArgumentException(
                "The source stream must be readable.", nameof(source));

        SslStream stream = RequireStream();

        // Attachment kinds use dedicated kind values so the server can
        // route them to AttachmentTransferServer without touching the
        // avatar path.
        await SendHandshakeAsync(
            stream, transferToken, "attachment_upload", cancellationToken);

        if (!await ReadStatusAsync(stream, cancellationToken))
            return false;

        if (length <= 0 || length > FileTransferLimits.MaxAttachmentBytes)
        {
            throw new ArgumentException(
                "Attachment length exceeds the allowed size.",
                nameof(length));
        }

        await FileTransferFraming.WriteFromStreamAsync(
            stream, source, length, cancellationToken, progress);

        // Server confirms storage + DB update.
        return await ReadStatusAsync(stream, cancellationToken);
    }

    /// <summary>
    /// Streaming attachment download (M6-T2c, D2/D3): authenticates
    /// with the token, then streams the payload into
    /// <paramref name="target"/> in 64 KB chunks via
    /// <see cref="FileTransferFraming.CopyPayloadToStreamAsync"/>.
    /// Memory use is bounded by the copy buffer — never the payload
    /// size. On ANY failure (premature EOF, cancellation, write error)
    /// the bytes already written remain the caller's responsibility to
    /// discard — the method never reports partial success. Returns
    /// null when the server rejected the token or has no such file.
    /// </summary>
    public async Task<(string ContentType, long BytesWritten)?> DownloadStreamAsync(
        string transferToken,
        Stream target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.CanWrite)
            throw new ArgumentException(
                "The target stream must be writable.", nameof(target));

        SslStream stream = RequireStream();

        await SendHandshakeAsync(
            stream, transferToken, "attachment_download", cancellationToken);

        if (!await ReadStatusAsync(stream, cancellationToken))
            return null;

        int? typeLength = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: 64, cancellationToken);

        if (typeLength is null)
            throw new EndOfStreamException(
                "Server closed the connection before the attachment.");

        byte[] typeBytes = await FileTransferFraming.ReadPayloadAsync(
            stream, typeLength.Value, cancellationToken);

        int? contentLength = await FileTransferFraming.ReadHeaderAsync(
            stream, FileTransferLimits.MaxTransferBytes, cancellationToken);

        if (contentLength is null)
            throw new EndOfStreamException(
                "Server closed the connection before the attachment.");

        await FileTransferFraming.CopyPayloadToStreamAsync(
            stream, contentLength.Value, target, cancellationToken);

        return (Encoding.UTF8.GetString(typeBytes), contentLength.Value);
    }

    private async Task SendHandshakeAsync(
        SslStream stream,
        string transferToken,
        string kind,
        CancellationToken cancellationToken)
    {
        byte[] tokenBytes = Encoding.UTF8.GetBytes(transferToken);
        await FileTransferFraming.WriteTransferAsync(
            stream, tokenBytes, cancellationToken);

        byte[] kindBytes = Encoding.UTF8.GetBytes(kind);
        await FileTransferFraming.WriteTransferAsync(
            stream, kindBytes, cancellationToken);
    }

    private static async Task<bool> ReadStatusAsync(
        SslStream stream,
        CancellationToken cancellationToken)
    {
        byte[] status = new byte[1];
        int read = await stream.ReadAsync(status, cancellationToken);

        return read == 1 && status[0] == 0;
    }

    private SslStream RequireStream() =>
        _tlsStream ?? throw new InvalidOperationException(
            "File transfer connection is not open.");

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _tlsStream?.Dispose();
        _client.Dispose();
        await Task.CompletedTask;
    }
}
