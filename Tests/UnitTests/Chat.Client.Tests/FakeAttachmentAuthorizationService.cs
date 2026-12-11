using Chat.Server.Core.Files;

namespace Chat.Client.Tests;

/// <summary>
/// Test fake for <see cref="IAttachmentAuthorizationService"/>
/// (M6-T2d-1). Lets loopback/timeout/admission tests control the
/// transfer-start recheck outcome without a database.
/// </summary>
public sealed class FakeAttachmentAuthorizationService
    : IAttachmentAuthorizationService
{
    /// <summary>Upload status returned by every call.
    /// Default: Allowed (loopback transport tests exercise the happy
    /// path; denial tests override this).</summary>
    public AttachmentAuthorizationStatus UploadStatus { get; set; }
        = AttachmentAuthorizationStatus.Allowed;

    /// <summary>Download status returned by every call.</summary>
    public AttachmentAuthorizationStatus DownloadStatus { get; set; }
        = AttachmentAuthorizationStatus.Allowed;

    /// <summary>Storage name returned for allowed downloads.</summary>
    public string? DownloadStorageName { get; set; } = "stored-attachment";

    /// <summary>Number of upload authorization calls observed.</summary>
    public int UploadCalls { get; private set; }

    /// <summary>Number of download authorization calls observed.</summary>
    public int DownloadCalls { get; private set; }

    /// <summary>Ordered log of call names — used to assert the recheck
    /// runs BEFORE the first payload byte / storage open.</summary>
    public List<string> CallOrder { get; } = new();

    public Task<AttachmentAuthorizationStatus> AuthorizeUploadAsync(
        string callerUsername,
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        UploadCalls++;
        CallOrder.Add($"upload:{callerUsername}:{conversationId}");
        return Task.FromResult(UploadStatus);
    }

    public Task<(AttachmentAuthorizationStatus Status, string? StorageName)>
        AuthorizeDownloadAsync(
            string callerUsername,
            long messageId,
            CancellationToken cancellationToken = default)
    {
        DownloadCalls++;
        CallOrder.Add($"download:{callerUsername}:{messageId}");
        return Task.FromResult(
            (DownloadStatus, DownloadStorageName));
    }
}
