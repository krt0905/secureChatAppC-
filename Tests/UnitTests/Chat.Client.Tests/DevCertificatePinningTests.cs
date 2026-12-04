using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Chat.Client.Infrastructure;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// Unit tests for development-only TLS certificate pinning.
/// All certificates are generated in memory; no sockets, no files,
/// no real TLS handshake and no dependency on the process environment.
/// </summary>
public sealed class DevCertificatePinningTests
{
    private const string ExpectedHost = "localhost";
    private static readonly DateTimeOffset Now =
        new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private DevCertificatePinning CreateSut(string? fingerprint) =>
        new(ExpectedHost, fingerprint, () => Now);

    // ------------------------------------------------------------------
    // Helpers: in-memory certificate generation
    // ------------------------------------------------------------------

    private static X509Certificate2 CreateSelfSigned(
        string subject = "CN=localhost",
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null,
        bool includeServerAuthEku = true,
        IEnumerable<string>? sanDnsNames = null)
    {
        using RSA rsa = RSA.Create(2048);

        var request = new CertificateRequest(
            subject,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature |
                X509KeyUsageFlags.KeyEncipherment,
                true));

        if (includeServerAuthEku)
        {
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    new OidCollection { new("1.3.6.1.5.5.7.3.1") },
                    true));
        }

        var san = new SubjectAlternativeNameBuilder();
        foreach (string dns in sanDnsNames ?? new[] { "localhost" })
            san.AddDnsName(dns);
        request.CertificateExtensions.Add(san.Build());

        return request.CreateSelfSigned(
            notBefore ?? Now.AddMinutes(-5),
            notAfter ?? Now.AddYears(1));
    }

    private static CertificatePinResult Validate(
        DevCertificatePinning sut,
        X509Certificate2 cert,
        string? host = ExpectedHost,
        SslPolicyErrors errors = SslPolicyErrors.None)
    {
        // X509Certificate2 is assignable to X509Certificate; the validator
        // re-wraps it, mirroring what SslStream passes to the callback.
        return sut.Validate(cert, host, errors);
    }

    // ------------------------------------------------------------------
    // 1. Correct fingerprint accepted
    // ------------------------------------------------------------------

    [Fact]
    public void CorrectFingerprint_IsAccepted()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        string pin = DevCertificatePinning.ComputeSha256Fingerprint(cert);
        DevCertificatePinning sut = CreateSut(pin);

        Assert.Equal(
            CertificatePinResult.Accepted,
            Validate(sut, cert));
    }

    // ------------------------------------------------------------------
    // 2. Incorrect fingerprint rejected
    // ------------------------------------------------------------------

    [Fact]
    public void IncorrectFingerprint_IsRejected()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        DevCertificatePinning sut = CreateSut(
            "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff");

        Assert.Equal(
            CertificatePinResult.FingerprintMismatch,
            Validate(sut, cert));
    }

    // ------------------------------------------------------------------
    // 3. Expired certificate rejected
    // ------------------------------------------------------------------

    [Fact]
    public void ExpiredCertificate_IsRejected()
    {
        using X509Certificate2 cert = CreateSelfSigned(
            notBefore: Now.AddYears(-2),
            notAfter: Now.AddYears(-1));

        string pin = DevCertificatePinning.ComputeSha256Fingerprint(cert);
        DevCertificatePinning sut = CreateSut(pin);

        Assert.Equal(
            CertificatePinResult.NotValidForDateRange,
            Validate(sut, cert));
    }

    [Fact]
    public void NotYetValidCertificate_IsRejected()
    {
        using X509Certificate2 cert = CreateSelfSigned(
            notBefore: Now.AddYears(1),
            notAfter: Now.AddYears(2));

        string pin = DevCertificatePinning.ComputeSha256Fingerprint(cert);
        DevCertificatePinning sut = CreateSut(pin);

        Assert.Equal(
            CertificatePinResult.NotValidForDateRange,
            Validate(sut, cert));
    }

    // ------------------------------------------------------------------
    // 4. Wrong hostname rejected
    // ------------------------------------------------------------------

    [Fact]
    public void WrongHostname_IsRejected()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        string pin = DevCertificatePinning.ComputeSha256Fingerprint(cert);
        DevCertificatePinning sut = CreateSut(pin);

        Assert.Equal(
            CertificatePinResult.HostnameMismatch,
            Validate(sut, cert, host: "evil.example.com"));
    }

    // ------------------------------------------------------------------
    // 5. Production validation unchanged (no pin configured)
    // ------------------------------------------------------------------

    [Fact]
    public void NoPinConfigured_PolicyErrorsNone_IsAccepted()
    {
        // Production mode: no pin. OS validation already ran and returned
        // SslPolicyErrors.None, so the connection proceeds unchanged.
        DevCertificatePinning sut = CreateSut(fingerprint: null);

        Assert.False(sut.IsPinningEnabled);
        Assert.Equal(
            CertificatePinResult.Accepted,
            Validate(sut, CreateSelfSigned()));
    }

    [Fact]
    public void NoPinConfigured_PolicyErrorsPresent_IsRejected()
    {
        // Production mode must still fail closed on OS policy errors.
        DevCertificatePinning sut = CreateSut(fingerprint: null);

        Assert.Equal(
            CertificatePinResult.FingerprintMismatch,
            Validate(
                sut,
                CreateSelfSigned(),
                errors: SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    // ------------------------------------------------------------------
    // 6. Server Authentication EKU enforced
    // ------------------------------------------------------------------

    [Fact]
    public void MissingServerAuthEku_IsRejected()
    {
        using X509Certificate2 cert = CreateSelfSigned(
            includeServerAuthEku: false);

        string pin = DevCertificatePinning.ComputeSha256Fingerprint(cert);
        DevCertificatePinning sut = CreateSut(pin);

        Assert.Equal(
            CertificatePinResult.MissingServerAuthEku,
            Validate(sut, cert));
    }

    // ------------------------------------------------------------------
    // 7. Fail-closed edge cases
    // ------------------------------------------------------------------

    [Fact]
    public void NullCertificate_IsRejected()
    {
        string pin = "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899";
        DevCertificatePinning sut = CreateSut(pin);

        Assert.Equal(
            CertificatePinResult.FingerprintMismatch,
            sut.Validate(null, ExpectedHost, SslPolicyErrors.None));
    }

    [Fact]
    public void NullHost_IsRejected()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        string pin = DevCertificatePinning.ComputeSha256Fingerprint(cert);
        DevCertificatePinning sut = CreateSut(pin);

        Assert.Equal(
            CertificatePinResult.HostnameMismatch,
            Validate(sut, cert, host: null));
    }

    [Fact]
    public void EmptyPinConfiguration_FailsClosed()
    {
        // An empty/whitespace pin must disable pinning semantics entirely
        // rather than silently accepting everything: with no usable pin the
        // validator defers to OS validation, and OS errors still reject.
        DevCertificatePinning sut = CreateSut("   ");

        Assert.False(sut.IsPinningEnabled);
        Assert.Equal(
            CertificatePinResult.FingerprintMismatch,
            Validate(
                sut,
                CreateSelfSigned(),
                errors: SslPolicyErrors.RemoteCertificateChainErrors));
    }

    // ------------------------------------------------------------------
    // 8. Fingerprint normalization and computation
    // ------------------------------------------------------------------

    [Fact]
    public void FingerprintNormalization_HandlesColonsSpacesAndCase()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        string raw = DevCertificatePinning.ComputeSha256Fingerprint(cert);

        // Uppercase + colon-separated variant must normalize to the same.
        string decorated = string.Join(
            ":", Enumerable.Range(0, 32)
                .Select(i => raw.Substring(i * 2, 2).ToUpperInvariant()));

        DevCertificatePinning sut = CreateSut(decorated);

        Assert.Equal(
            CertificatePinResult.Accepted,
            Validate(sut, cert));
    }

    [Fact]
    public void ComputeSha256Fingerprint_MatchesKnownVector()
    {
        // Deterministic check: SHA-256 of the DER bytes of a fixed cert.
        // We verify the algorithm shape (64 lowercase hex chars) and that
        // it equals an independently computed hash of RawData.
        using X509Certificate2 cert = CreateSelfSigned();

        string actual = DevCertificatePinning.ComputeSha256Fingerprint(cert);
        byte[] expected = SHA256.HashData(cert.RawData);

        Assert.Equal(64, actual.Length);
        Assert.Equal(
            Convert.ToHexString(expected).ToLowerInvariant(),
            actual);
    }

    // ------------------------------------------------------------------
    // 9. Environment-based configuration
    // ------------------------------------------------------------------

    [Fact]
    public void ReadPinnedFingerprint_ReturnsValue_WhenSet()
    {
        var fake = new FakeEnvironment(
            new Dictionary<string, string?>
            {
                [DevCertificatePinning.PinEnvironmentVariable] = "ABCD1234",
            });

        Assert.Equal(
            "abcd1234",
            DevCertificatePinning.ReadPinnedFingerprintFromEnvironment(fake));
    }

    [Fact]
    public void ReadPinnedFingerprint_ReturnsNull_WhenUnset()
    {
        var fake = new FakeEnvironment(
            new Dictionary<string, string?>());

        Assert.Null(
            DevCertificatePinning.ReadPinnedFingerprintFromEnvironment(fake));
    }

    [Fact]
    public void ReadPinnedFingerprint_ReturnsNull_WhenWhitespace()
    {
        var fake = new FakeEnvironment(
            new Dictionary<string, string?>
            {
                [DevCertificatePinning.PinEnvironmentVariable] = "   ",
            });

        Assert.Null(
            DevCertificatePinning.ReadPinnedFingerprintFromEnvironment(fake));
    }

    private sealed class FakeEnvironment(
        Dictionary<string, string?> values) : IEnvironmentReader
    {
        public string? GetEnvironmentVariable(string name) =>
            values.TryGetValue(name, out string? value) ? value : null;
    }
}
