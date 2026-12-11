using System.Collections.Concurrent;
using System.Security.Cryptography;
using Chat.Protocol;
using Chat.Server.Core.Files;

namespace Chat.Server;

/// <summary>
/// In-memory implementation of <see cref="IFileTransferTokenService"/>
/// (M3-T4). Tickets live only in server memory: they are issued on the
/// authenticated main connection and redeemed once on the dedicated
/// file-transfer TLS connection within a 60-second window.
///
/// Thread safety: a ConcurrentDictionary plus TryRemove gives atomic
/// single-use semantics — exactly one concurrent redemption wins.
/// Expired tickets are rejected on redemption and evicted lazily.
/// </summary>
public sealed class FileTransferTokenService : IFileTransferTokenService
{
    public const string KindUpload = "upload";
    public const string KindDownload = "download";

    // M6-T2c: streaming attachment kinds. Same single-use, 60-second
    // ticket semantics as the avatar kinds; only the wire kind value
    // differs (see AttachmentTransferServer).
    public const string KindAttachmentUpload = "attachment_upload";
    public const string KindAttachmentDownload = "attachment_download";

    private readonly ConcurrentDictionary<string, FileTransferTicket> _tickets =
        new(StringComparer.Ordinal);

    private readonly TimeSpan _lifetime;
    private readonly Func<DateTimeOffset> _utcNow;

    public FileTransferTokenService(
        TimeSpan? lifetime = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _lifetime = lifetime ?? FileTransferLimits.TokenLifetime;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Number of live (not yet redeemed) tickets.</summary>
    public int Count => _tickets.Count;

    public FileTransferTicket Issue(string username, string kind)
    {
        return IssueAttachment(username, kind, claims: null);
    }

    public FileTransferTicket IssueAttachment(
        string username,
        string kind,
        AttachmentTransferClaims? claims)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException(
                "Username is required.", nameof(username));

        if (kind is not (KindUpload or KindDownload or
                KindAttachmentUpload or KindAttachmentDownload))
        {
            throw new ArgumentException(
                "Unknown transfer kind.", nameof(kind));
        }

        // M6-T2d: attachment tickets MUST be claim-bound (fail-closed
        // — the transfer server rejects an attachment ticket without
        // claims). Avatar kinds keep their claim-free behavior.
        if (claims is null &&
            kind is KindAttachmentUpload or KindAttachmentDownload)
        {
            throw new ArgumentException(
                "Attachment tickets require transfer claims.", nameof(claims));
        }

        // 256 bits of randomness; opaque to the client.
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        string token = Convert.ToHexString(bytes).ToLowerInvariant();

        var ticket = new FileTransferTicket(
            token, username, kind, _utcNow().Add(_lifetime), claims);

        _tickets[token] = ticket;
        EvictExpired();

        return ticket;
    }

    public FileTransferTicket? Redeem(string token, string kind)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        // TryRemove is the single-use gate: only one caller can win.
        if (!_tickets.TryRemove(token, out FileTransferTicket? ticket))
            return null;

        DateTimeOffset now = _utcNow();

        if (now >= ticket.ExpiresAtUtc)
            return null;

        if (!string.Equals(ticket.Kind, kind, StringComparison.Ordinal))
            return null;

        return ticket;
    }

    private void EvictExpired()
    {
        DateTimeOffset now = _utcNow();

        foreach (var entry in _tickets)
        {
            if (now >= entry.Value.ExpiresAtUtc)
            {
                _tickets.TryRemove(entry.Key, out _);
            }
        }
    }
}
