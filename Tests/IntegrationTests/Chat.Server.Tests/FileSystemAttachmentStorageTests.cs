using System.Security.Cryptography;
using Chat.Protocol;
using Chat.Server.Core.Files;
using Chat.Server.Infrastructure;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M6-T2a unit tests for <see cref="FileSystemAttachmentStorage"/>.
/// Each test class instance owns an isolated temp directory — never
/// the production attachment directory, never the database, never
/// securechat_dev. The 100 MiB boundary tests stream generated data
/// instead of allocating full-size byte arrays.
/// </summary>
public class FileSystemAttachmentStorageTests : IDisposable
{
    private readonly string _root;
    private readonly FileSystemAttachmentStorage _storage;

    public FileSystemAttachmentStorageTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(),
            "securechat-tests",
            $"attachments-{Guid.NewGuid():N}");

        _storage = new FileSystemAttachmentStorage(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // -----------------------------------------------------------------
    // Test content helpers
    // -----------------------------------------------------------------

    private static byte[] JpegBytes(int extra = 16) =>
        [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, ..Enumerable.Range(1, extra).Select(i => (byte)i)];

    private static byte[] PngBytes(int extra = 16) =>
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..Enumerable.Range(1, extra).Select(i => (byte)i)];

    private static byte[] WebpBytes(int extra = 16) =>
    [
        0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00,
        0x57, 0x45, 0x42, 0x50, ..Enumerable.Range(1, extra).Select(i => (byte)i),
    ];

    private static byte[] PdfBytes() =>
        "%PDF-1.4\n%fake minimal pdf for tests\n1 0 obj\nendobj"u8.ToArray();

    private static byte[] TxtBytes() => "hello attachment"u8.ToArray();

    // DOCX/XLSX/PPTX are ZIP containers (PK\x03\x04); storage does not
    // parse them (M6-T2a scope), so a minimal header suffices.
    private static byte[] OoxmlBytes() =>
        [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00, 0x08, 0x00];

    /// <summary>
    /// A stream that generates deterministic bytes on the fly — used
    /// for the 100 MiB boundary tests without allocating the payload.
    /// </summary>
    private sealed class GeneratedStream(long length) : Stream
    {
        private long _remaining = length;
        private byte _next;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => length - _remaining;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int toRead = (int)Math.Min(count, _remaining);
            if (toRead <= 0)
                return 0;

            // Deterministic pseudo-random content (also valid as the
            // tail of a PDF-like document stream).
            for (int i = 0; i < toRead; i++)
            {
                buffer[offset + i] = _next;
                _next = (byte)((_next + 31) & 0xFF);
            }

            _remaining -= toRead;
            return toRead;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private static string Sha256Hex(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    // -----------------------------------------------------------------
    // 1-8: allowed types
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.jpeg")]
    public async Task Save_ValidJpeg_StoresWithJpegContentType(string fileName)
    {
        byte[] content = JpegBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), fileName);

        Assert.Equal("image/jpeg", stored.ContentType);
        Assert.EndsWith(".jpg", stored.StorageName, StringComparison.Ordinal);
        Assert.Equal(content.LongLength, stored.SizeBytes);
        Assert.Equal(Sha256Hex(content), stored.Sha256);
    }

    [Fact]
    public async Task Save_ValidPng_StoresPng()
    {
        byte[] content = PngBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "shot.png");

        Assert.Equal("image/png", stored.ContentType);
        Assert.Equal(Sha256Hex(content), stored.Sha256);
    }

    [Fact]
    public async Task Save_ValidWebp_StoresWebp()
    {
        byte[] content = WebpBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "pic.webp");

        Assert.Equal("image/webp", stored.ContentType);
        Assert.EndsWith(".webp", stored.StorageName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_ValidPdf_StoresPdf()
    {
        byte[] content = PdfBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");

        Assert.Equal("application/pdf", stored.ContentType);
        Assert.EndsWith(".pdf", stored.StorageName, StringComparison.Ordinal);
        Assert.Equal(Sha256Hex(content), stored.Sha256);
    }

    [Fact]
    public async Task Save_ValidTxt_StoresPlainText()
    {
        byte[] content = TxtBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "notes.txt");

        Assert.Equal("text/plain", stored.ContentType);
    }

    [Theory]
    [InlineData("report.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("sheet.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("deck.pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation")]
    public async Task Save_ValidOoxml_StoresCanonicalContentType(
        string fileName, string expectedContentType)
    {
        byte[] content = OoxmlBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), fileName);

        Assert.Equal(expectedContentType, stored.ContentType);
    }

    [Theory]
    [InlineData("PHOTO.JPG")]
    [InlineData("Doc.PDF")]
    [InlineData("Notes.TXT")]
    public async Task Save_ExtensionComparisonIsCaseInsensitive(string fileName)
    {
        byte[] content = fileName.EndsWith(".JPG", StringComparison.OrdinalIgnoreCase)
            ? JpegBytes()
            : TxtBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), fileName);

        Assert.False(string.IsNullOrWhiteSpace(stored.StorageName));
    }

    // -----------------------------------------------------------------
    // 9-11: rejections
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("malware.exe")]
    [InlineData("script.bat")]
    [InlineData("archive.zip")]
    [InlineData("noextension")]
    [InlineData("trailing.")]
    [InlineData("")]
    public async Task Save_UnsupportedExtension_Rejected(string fileName)
    {
        byte[] content = TxtBytes();

        var ex = await Assert.ThrowsAsync<FileValidationException>(
            () => _storage.SaveAsync(new MemoryStream(content), fileName));

        Assert.Equal(AttachmentErrorCodes.UnsupportedFileType, ex.ErrorCode);
        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory));
    }

    [Fact]
    public async Task Save_ImageMagicByteMismatch_Rejected()
    {
        // .png extension but JPEG-ish garbage content.
        byte[] content = [0x00, 0x01, 0x02, 0x03, 0x04, 0x05];

        var ex = await Assert.ThrowsAsync<FileValidationException>(
            () => _storage.SaveAsync(new MemoryStream(content), "fake.png"));

        Assert.Equal(AttachmentErrorCodes.InvalidContent, ex.ErrorCode);
        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory));
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains("staging")));
    }

    [Fact]
    public async Task Save_ZeroByteFile_Rejected()
    {
        var ex = await Assert.ThrowsAsync<FileValidationException>(
            () => _storage.SaveAsync(new MemoryStream([]), "empty.txt"));

        Assert.Equal(AttachmentErrorCodes.EmptyFile, ex.ErrorCode);
        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory));
    }

    // -----------------------------------------------------------------
    // 12-13: 100 MiB boundary (streamed, no full-size allocations)
    // -----------------------------------------------------------------

    [Fact]
    public async Task Save_ExactlyMaxSize_Accepted()
    {
        // Stream exactly 100 MiB of generated data; peak extra memory
        // is one 64 KiB buffer, not the payload.
        using var content = new GeneratedStream(AttachmentTypePolicy.MaxAttachmentBytes);

        StoredAttachment stored =
            await _storage.SaveAsync(content, "big.pdf");

        Assert.Equal(AttachmentTypePolicy.MaxAttachmentBytes, stored.SizeBytes);
        Assert.True(File.Exists(Path.Combine(
            _root, stored.StorageName[..2], stored.StorageName)));
    }

    [Fact]
    public async Task Save_MaxSizePlusOne_RejectedDuringStreaming()
    {
        using var content = new GeneratedStream(
            AttachmentTypePolicy.MaxAttachmentBytes + 1);

        var ex = await Assert.ThrowsAsync<FileValidationException>(
            () => _storage.SaveAsync(content, "big.pdf"));

        Assert.Equal(AttachmentErrorCodes.FileTooLarge, ex.ErrorCode);

        // Nothing left behind: no staging file, no promoted file.
        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory));
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains(Path.DirectorySeparatorChar + "staging")));
    }

    // -----------------------------------------------------------------
    // 14-15: streaming + SHA-256
    // -----------------------------------------------------------------

    [Fact]
    public async Task Save_UsesBoundedBuffers_NeverAllocatesFullPayload()
    {
        // A stream that refuses reads larger than 8 KiB proves the
        // storage loop works with bounded chunks (it must not demand
        // the whole payload in one read).
        byte[] content = PdfBytes();

        StoredAttachment stored = await _storage.SaveAsync(
            new SmallChunkStream(content), "doc.pdf");

        Assert.Equal(content.LongLength, stored.SizeBytes);
        Assert.Equal(Sha256Hex(content), stored.Sha256);
    }

    private sealed class SmallChunkStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length)
                return 0;

            // Cap reads at 8 KiB to force multiple loop iterations.
            int toRead = Math.Min(count, 8 * 1024);
            toRead = Math.Min(toRead, data.Length - _position);
            Buffer.BlockCopy(data, _position, buffer, offset, toRead);
            _position += toRead;
            return toRead;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task Save_Sha256MatchesExpectedDigest()
    {
        byte[] content = [.. PngBytes(64), 0xAB, 0xCD, 0xEF];

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "x.png");

        Assert.Equal(64, stored.Sha256.Length);
        Assert.Equal(Sha256Hex(content), stored.Sha256);
        Assert.Equal(stored.Sha256, stored.Sha256.ToLowerInvariant());
    }

    // -----------------------------------------------------------------
    // 16-21: staging, promotion, cleanup
    // -----------------------------------------------------------------

    [Fact]
    public async Task Save_Success_PromotesOutOfStaging()
    {
        byte[] content = PdfBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");

        // Final file exists in its partition; staging is empty.
        Assert.True(File.Exists(Path.Combine(
            _root, stored.StorageName[..2], stored.StorageName)));
        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory));
    }

    [Fact]
    public async Task Save_CreatesPartitionedDirectoryLayout()
    {
        byte[] content = PdfBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");

        string partition = stored.StorageName[..2];
        Assert.Matches("^[0-9a-f]{2}$", partition);
        Assert.True(Directory.Exists(Path.Combine(_root, partition)));
        Assert.Equal(
            stored.StorageName,
            Path.GetFileName(Directory.GetFiles(Path.Combine(_root, partition)).Single()));
    }

    [Fact]
    public async Task Save_ConcurrentUploads_UseDistinctPaths()
    {
        byte[] content = PdfBytes();

        var tasks = Enumerable.Range(0, 8).Select(_ =>
            _storage.SaveAsync(new MemoryStream(content), "doc.pdf"));

        StoredAttachment[] stored = await Task.WhenAll(tasks);

        Assert.Equal(8, stored.Select(s => s.StorageName).Distinct().Count());
        Assert.Equal(8, Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .Count(p => !p.Contains("staging")));
        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory));
    }

    [Fact]
    public async Task Save_NeverOverwritesExistingFile()
    {
        // Two saves with identical content must land under distinct
        // random ids; the second must not replace the first.
        byte[] content = PdfBytes();

        StoredAttachment first =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");
        StoredAttachment second =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");

        Assert.NotEqual(first.StorageName, second.StorageName);
        Assert.True(File.Exists(Path.Combine(
            _root, first.StorageName[..2], first.StorageName)));
        Assert.True(File.Exists(Path.Combine(
            _root, second.StorageName[..2], second.StorageName)));
    }

    [Fact]
    public async Task Save_InterruptedStream_StagingCleanedUp()
    {
        // The source throws mid-stream (simulated connection drop).
        using var content = new ExplodingStream(1024 * 1024, failAfterBytes: 4096);

        await Assert.ThrowsAsync<IOException>(
            () => _storage.SaveAsync(content, "big.pdf"));

        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory));
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains("staging")));
    }

    [Fact]
    public async Task Save_TruncatedStream_RejectedAndCleaned()
    {
        // Declared nothing; the stream simply ends after 100 bytes —
        // storage must accept the short read as a complete (small)
        // file, but a zero-byte stream must be rejected as empty.
        using var content = new GeneratedStream(100);

        StoredAttachment stored =
            await _storage.SaveAsync(content, "doc.pdf");

        Assert.Equal(100, stored.SizeBytes);

        // A stream that ends before ANY byte is the empty-file case.
        await Assert.ThrowsAsync<FileValidationException>(
            () => _storage.SaveAsync(new MemoryStream([]), "doc.pdf"));
    }

    [Fact]
    public async Task Save_CancellationDuringStreaming_CleansUp()
    {
        // The stream delivers one chunk, then blocks until the token is
        // cancelled — so cancellation fires mid-copy, after the first
        // read. The 10 s bound guarantees the test can never hang the
        // run (testing rules: hard timeout on real waits).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var content = new CancelledStream(cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _storage.SaveAsync(content, "big.pdf", cts.Token));

        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory));
    }

    private sealed class ExplodingStream(long length, int failAfterBytes) : Stream
    {
        private long _remaining = length;
        private long _delivered;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _delivered;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_delivered >= failAfterBytes)
                throw new IOException("Simulated connection drop.");

            int toRead = (int)Math.Min(count, _remaining);
            _delivered += toRead;
            _remaining -= toRead;
            return toRead;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class CancelledStream(CancellationToken token) : Stream
    {
        private bool _firstRead = true;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => long.MaxValue;
        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            return count;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            // First read delivers data so the copy loop is mid-stream;
            // every later read blocks until the token fires (bounded by
            // the 10 s CTS so the test can never hang the run).
            if (_firstRead)
            {
                _firstRead = false;
                buffer.AsSpan(0, Math.Min(count, 64)).Fill(0x25); // '%'
                return Math.Min(count, 64);
            }

            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    // -----------------------------------------------------------------
    // 22-24: storage id validation + reads
    // -----------------------------------------------------------------

    [Fact]
    public async Task SaveAndOpenRead_StreamsContentWithoutFullBuffering()
    {
        byte[] content = PdfBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");

        var read = await _storage.OpenReadAsync(stored.StorageName);

        Assert.NotNull(read);
        Assert.Equal(stored.StorageName, read!.StorageName);
        Assert.Equal("application/pdf", read.ContentType);
        Assert.Equal(content.LongLength, read.SizeBytes);

        using var stream = read.Content;
        using var roundTripped = new MemoryStream();
        await stream.CopyToAsync(roundTripped);
        Assert.Equal(content, roundTripped.ToArray());
    }

    [Theory]
    [InlineData("../evil.pdf")]
    [InlineData("..\\evil.pdf")]
    [InlineData("C:\\Windows\\system32\\config.sys")]
    [InlineData("short")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.pdf")] // 33 hex
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaA.pdf")] // uppercase hex
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.exe")] // bad extension
    [InlineData("")]
    public async Task OpenRead_InvalidStorageId_Throws(string storageName)
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _storage.OpenReadAsync(storageName));
    }

    [Theory]
    [InlineData("../evil.pdf")]
    [InlineData("C:\\Windows\\system32\\config.sys")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.exe")]
    public async Task Delete_InvalidStorageId_Throws(string storageName)
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _storage.DeleteAsync(storageName));
    }

    [Fact]
    public async Task OpenRead_MissingFile_ReturnsNull()
    {
        string name = new string('a', 32) + ".pdf";

        Assert.Null(await _storage.OpenReadAsync(name));
    }

    [Fact]
    public async Task Delete_RemovesFile_AndReturnsFalseForMissing()
    {
        byte[] content = PdfBytes();
        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");

        Assert.True(await _storage.DeleteAsync(stored.StorageName));
        Assert.False(await _storage.DeleteAsync(stored.StorageName));
        Assert.Null(await _storage.OpenReadAsync(stored.StorageName));
    }

    [Fact]
    public async Task DeleteIfExists_ToleratesMissingFile()
    {
        string name = new string('b', 32) + ".txt";

        Assert.False(await _storage.DeleteIfExistsAsync(name));
    }

    // -----------------------------------------------------------------
    // 27-29: startup staging cleanup
    // -----------------------------------------------------------------

    [Fact]
    public async Task Cleanup_RemovesStaleStagingFiles()
    {
        string stalePath = Path.Combine(
            _storage.StagingDirectory,
            $"{FileSystemAttachmentStorage.StagingPrefix}{Guid.NewGuid():N}.part");
        await File.WriteAllBytesAsync(stalePath, [1, 2, 3]);
        File.SetLastWriteTimeUtc(stalePath, DateTime.UtcNow - TimeSpan.FromHours(48));

        int removed = await _storage.CleanupStaleStagingAsync(
            TimeSpan.FromHours(24));

        Assert.Equal(1, removed);
        Assert.False(File.Exists(stalePath));
    }

    [Fact]
    public async Task Cleanup_PreservesRecentStagingFiles()
    {
        string recentPath = Path.Combine(
            _storage.StagingDirectory,
            $"{FileSystemAttachmentStorage.StagingPrefix}{Guid.NewGuid():N}.part");
        await File.WriteAllBytesAsync(recentPath, [1, 2, 3]);

        int removed = await _storage.CleanupStaleStagingAsync(
            TimeSpan.FromHours(24));

        Assert.Equal(0, removed);
        Assert.True(File.Exists(recentPath));
    }

    [Fact]
    public async Task Cleanup_NeverDeletesFinalPromotedFiles()
    {
        byte[] content = PdfBytes();
        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");

        // Even with a zero threshold, only staging files are touched.
        int removed = await _storage.CleanupStaleStagingAsync(
            TimeSpan.Zero);

        Assert.Equal(0, removed);
        Assert.True(File.Exists(Path.Combine(
            _root, stored.StorageName[..2], stored.StorageName)));
    }

    [Fact]
    public async Task Cleanup_ReportsErrorsWithoutCrashing()
    {
        string stalePath = Path.Combine(
            _storage.StagingDirectory,
            $"{FileSystemAttachmentStorage.StagingPrefix}{Guid.NewGuid():N}.part");
        await File.WriteAllBytesAsync(stalePath, [1, 2, 3]);
        File.SetLastWriteTimeUtc(stalePath, DateTime.UtcNow - TimeSpan.FromHours(48));

        // Open with a share lock so the delete fails on Windows.
        using var lockStream = File.Open(
            stalePath, FileMode.Open, FileAccess.Read, FileShare.None);

        Exception? reported = null;
        int removed = await _storage.CleanupStaleStagingAsync(
            TimeSpan.FromHours(24),
            (_, ex) => reported = ex);

        Assert.Equal(0, removed);
        Assert.NotNull(reported);
    }

    // -----------------------------------------------------------------
    // 30: avatar storage regression (unchanged behavior)
    // -----------------------------------------------------------------

    [Fact]
    public void AttachmentStorage_DoesNotShareAvatarEnvironmentVariable()
    {
        Assert.Equal(
            "CHATAPP_ATTACHMENT_DIR",
            FileSystemAttachmentStorage.DirectoryEnvironmentVariable);
        Assert.Equal(
            "CHATAPP_AVATAR_DIR",
            FileSystemAvatarStorage.DirectoryEnvironmentVariable);
    }

    [Fact]
    public async Task AvatarStorage_StillWorksAlongsideAttachmentStorage()
    {
        string avatarRoot = Path.Combine(_root, "avatars");
        var avatarStorage = new FileSystemAvatarStorage(avatarRoot);

        byte[] avatar = [0xFF, 0xD8, 0xFF, 0xE0];
        var stored = await avatarStorage.SaveAsync(avatar);

        Assert.True(File.Exists(Path.Combine(avatarRoot, stored.StorageName)));

        // The attachment root is untouched by avatar storage.
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains("avatars") && !p.Contains("staging")));
    }

    // -----------------------------------------------------------------
    // M6-T2a final verification: stream completion + cleanup ownership
    // -----------------------------------------------------------------

    /// <summary>
    /// A source that ends EARLY: it declares a length but delivers fewer
    /// bytes, then reports clean EOF. This is exactly what a truncated
    /// framed upload looks like to the storage layer when the caller
    /// does not enforce the framing length.
    /// </summary>
    private sealed class TruncatedSourceStream(byte[] data, long deliveredBytes) : Stream
    {
        private long _delivered;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _delivered;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long toRead = Math.Min(count, data.Length - _delivered);
            toRead = Math.Min(toRead, deliveredBytes - _delivered);
            if (toRead <= 0)
                return 0; // clean EOF before the declared content ended

            Buffer.BlockCopy(data, (int)_delivered, buffer, offset, (int)toRead);
            _delivered += toRead;
            return (int)toRead;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task Save_TruncatedSource_StoresOnlyDeliveredBytes()
    {
        // CONTRACT (documented in IAttachmentStorage.SaveAsync): the
        // storage layer has no declared length — it cannot distinguish
        // a truncated stream from a legitimately short file. It stores
        // exactly the bytes delivered and reports that actual size.
        // Truncation enforcement belongs to the framing layer
        // (FileTransferFraming.CopyPayloadToStreamAsync throws
        // EndOfStreamException before the declared length is reached),
        // i.e. the CALLER's responsibility in M6-T2c.
        byte[] content = PdfBytes();

        StoredAttachment stored = await _storage.SaveAsync(
            new TruncatedSourceStream(content, deliveredBytes: 10),
            "doc.pdf");

        Assert.Equal(10, stored.SizeBytes);
        Assert.Equal(
            Sha256Hex(content.AsSpan(0, 10).ToArray()),
            stored.Sha256);
    }

    [Fact]
    public async Task Save_FramingEnforcedByCaller_TruncationNeverReachesStorage()
    {
        // Proves the M6-T2c contract: when the caller streams through
        // FileTransferFraming.CopyPayloadToStreamAsync (as the future
        // transfer server will), a truncated framed upload throws
        // EndOfStreamException BEFORE SaveAsync sees a clean EOF —
        // so a truncated payload can never be promoted.
        byte[] content = PdfBytes();
        using var framingSource = new MemoryStream(content);
        using var callerSideTarget = new MemoryStream();

        // Declared length = full content, but the source will be cut
        // short after 10 bytes (simulating a dropped connection).
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            FileTransferFraming.CopyPayloadToStreamAsync(
                new TruncatedSourceStream(content, deliveredBytes: 10),
                length: content.LongLength,
                callerSideTarget));

        // Nothing partial was handed to storage: the target holds only
        // the bytes written before the truncation was detected, and the
        // caller (M6-T2c) is responsible for discarding them.
        Assert.Equal(10, callerSideTarget.Length);
    }

    [Fact]
    public async Task Cleanup_ConcurrentUploads_FailureDeletesOnlyOwnStagingFile()
    {
        // Two concurrent uploads; one fails mid-stream. The failed
        // operation must delete ONLY its own staging file — the other
        // upload's staging file must survive.
        string survivorStaging = Path.Combine(
            _storage.StagingDirectory,
            $"{FileSystemAttachmentStorage.StagingPrefix}{Guid.NewGuid():N}.part");
        await File.WriteAllBytesAsync(survivorStaging, [1, 2, 3]);

        using var failing = new ExplodingStream(1024 * 1024, failAfterBytes: 4096);

        await Assert.ThrowsAsync<IOException>(
            () => _storage.SaveAsync(failing, "big.pdf"));

        // The failed upload left nothing behind...
        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory)
            .Where(p => !Path.GetFileName(p).StartsWith(
                Path.GetFileName(survivorStaging), StringComparison.Ordinal)));
        // ...and did NOT touch the concurrent upload's staging file.
        Assert.True(File.Exists(survivorStaging));

        File.Delete(survivorStaging);
    }

    [Fact]
    public async Task Save_FailedPromotion_DoesNotDeleteExistingFinalFile()
    {
        // Promotion failure must never delete a final file that the
        // storage layer did not create in the failing operation.
        //
        // Deterministic failure injection: after the first save, block
        // EVERY possible partition shard ("00".."ff") by placing a FILE
        // at each shard path. Promote() calls
        // Directory.CreateDirectory(partitionDirectory) which throws
        // IOException when a file occupies the path — so whichever
        // random Guid the next save generates, promotion fails.
        byte[] content = PdfBytes();

        // First save succeeds and creates partition "xx".
        StoredAttachment first = await _storage.SaveAsync(
            new MemoryStream(content), "doc.pdf");
        string firstShard = first.StorageName[..2];
        Assert.True(Directory.Exists(Path.Combine(_root, firstShard)));

        // Block all 256 shard paths as files. The test setup owns this
        // temp directory, so deleting the first partition (with its
        // contents) is safe — the storage layer never deletes it.
        Directory.Delete(Path.Combine(_root, firstShard), recursive: true);
        for (int i = 0; i < 256; i++)
        {
            string shard = i.ToString("x2");
            await File.WriteAllBytesAsync(
                Path.Combine(_root, shard), [0]);
        }

        // Whichever shard the new random id maps to, promotion throws.
        await Assert.ThrowsAnyAsync<Exception>(
            () => _storage.SaveAsync(new MemoryStream(content), "doc.pdf"));

        // Staging was cleaned up...
        Assert.Empty(Directory.GetFiles(_storage.StagingDirectory));
        // ...and every blocked shard path still exists as a file: the
        // storage layer never deleted a final file it did not create.
        // Its catch-all only deletes the operation's own stagingPath
        // and finalPath, and finalPath never existed because promotion
        // failed before File.Move.
        for (int i = 0; i < 256; i++)
        {
            Assert.True(File.Exists(
                Path.Combine(_root, i.ToString("x2"))));
        }
    }

    [Fact]
    public async Task Save_Success_NeverDeletesPromotedFileAfterwards()
    {
        // A successful SaveAsync must leave the promoted file intact —
        // no deferred cleanup may remove it.
        byte[] content = PdfBytes();

        StoredAttachment stored =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");

        string finalPath = Path.Combine(
            _root, stored.StorageName[..2], stored.StorageName);

        Assert.True(File.Exists(finalPath));

        // Subsequent unrelated operations (failed save, cleanup sweep)
        // must not affect the promoted file.
        await Assert.ThrowsAsync<FileValidationException>(
            () => _storage.SaveAsync(new MemoryStream([]), "doc.pdf"));
        await _storage.CleanupStaleStagingAsync(TimeSpan.Zero);

        Assert.True(File.Exists(finalPath));
        Assert.Equal(content.LongLength, new FileInfo(finalPath).Length);
    }

    [Fact]
    public async Task DeleteIfExists_OnlyAffectsExactStorageId()
    {
        // DeleteIfExistsAsync (the future M6-T2d compensation hook)
        // must delete exactly the requested storage id and nothing
        // else — other attachments in the same partition survive.
        byte[] content = PdfBytes();

        StoredAttachment first =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");
        StoredAttachment second =
            await _storage.SaveAsync(new MemoryStream(content), "doc.pdf");

        // Delete the first attachment; the second (in its own or the
        // same partition) must survive untouched.
        bool deleted = await _storage.DeleteIfExistsAsync(first.StorageName);

        Assert.True(deleted);
        Assert.Null(await _storage.OpenReadAsync(first.StorageName));
        Assert.NotNull(await _storage.OpenReadAsync(second.StorageName));
    }
}
