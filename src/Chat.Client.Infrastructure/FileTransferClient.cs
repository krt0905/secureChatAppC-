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
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _client.ConnectAsync(host, port, cancellationToken);

        DevCertificatePinning? pinning = string.IsNullOrWhiteSpace(_pinnedFingerprint)
            ? null
            : new DevCertificatePinning(
                expectedHost: host,
                expectedFingerprint: _pinnedFingerprint);

        var tls = new SslStream(
            _client.GetStream(),
            leaveInnerStreamOpen: false);

        try
        {
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols =
                        SslProtocols.Tls12 | SslProtocols.Tls13,
                    RemoteCertificateValidationCallback =
                        pinning is null
                            ? null
                            : (sender, cert, chain, errors) =>
                                pinning.Validate(cert, host, errors)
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
