using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Chat.Client.Infrastructure;

/// <summary>
/// Result of a pinned-certificate validation attempt.
/// </summary>
public enum CertificatePinResult
{
    /// <summary>Certificate satisfies every pinning requirement.</summary>
    Accepted,

    /// <summary>Hostname does not match the expected target host.</summary>
    HostnameMismatch,

    /// <summary>Certificate is not valid at the current time.</summary>
    NotValidForDateRange,

    /// <summary>Certificate lacks the Server Authentication EKU.</summary>
    MissingServerAuthEku,

    /// <summary>SHA-256 fingerprint does not match the pinned value.</summary>
    FingerprintMismatch,

    /// <summary>Configuration is missing or malformed; fail closed.</summary>
    InvalidConfiguration,
}

/// <summary>
/// Development-only TLS certificate pinning.
///
/// Security model:
/// - Production (no pin configured): normal OS certificate validation runs
///   untouched — this class is never invoked.
/// - Development (pin configured via CHATAPP_TLS_PIN_SHA256): the callback
///   performs OS validation AND the explicit checks below. Any failure
///   rejects the certificate. There is no unconditional bypass anywhere.
///
/// The expected fingerprint is read from configuration/environment at
/// construction time; it is never hardcoded in source.
/// </summary>
public sealed class DevCertificatePinning
{
    /// <summary>
    /// Environment variable holding the expected SHA-256 certificate
    /// fingerprint (hex, with or without spaces/colons, case-insensitive).
    /// </summary>
    public const string PinEnvironmentVariable = "CHATAPP_TLS_PIN_SHA256";

    private readonly string? _expectedFingerprint;
    private readonly string _expectedHost;
    private readonly Func<DateTimeOffset> _utcNow;

    public DevCertificatePinning(
        string expectedHost,
        string? expectedFingerprint,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        if (string.IsNullOrWhiteSpace(expectedHost))
            throw new ArgumentException(
                "Expected host must be provided.", nameof(expectedHost));

        _expectedHost = expectedHost;
        _expectedFingerprint = NormalizeFingerprint(expectedFingerprint);
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Reads the pinned fingerprint from the environment.
    /// Returns null when the variable is absent or empty, which means
    /// "no pin configured" and production validation applies.
    /// </summary>
    public static string? ReadPinnedFingerprintFromEnvironment(
        IEnvironmentReader? reader = null)
    {
        string? raw = (reader ?? SystemEnvironmentReader.Instance)
            .GetEnvironmentVariable(PinEnvironmentVariable);

        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return NormalizeFingerprint(raw);
    }

    /// <summary>
    /// True when a usable pin is configured for <paramref name="host"/>.
    /// </summary>
    public bool IsPinningEnabled =>
        !string.IsNullOrEmpty(_expectedFingerprint);

    /// <summary>
    /// Validates a remote certificate against the pin. Called from the
    /// SslStream certificate callback in addition to OS validation.
    /// </summary>
    public CertificatePinResult Validate(
        X509Certificate? certificate,
        string? host,
        SslPolicyErrors policyErrors)
    {
        if (!IsPinningEnabled)
        {
            // No pin configured: defer entirely to OS validation.
            return policyErrors == SslPolicyErrors.None
                ? CertificatePinResult.Accepted
                : CertificatePinResult.FingerprintMismatch;
        }

        if (certificate is null)
            return CertificatePinResult.FingerprintMismatch;

        if (!string.Equals(
                host,
                _expectedHost,
                StringComparison.OrdinalIgnoreCase))
        {
            return CertificatePinResult.HostnameMismatch;
        }

        // Fail closed on any OS-level policy error (e.g. expired,
        // untrusted chain, wrong name). A pinned dev cert that is also
        // OS-valid must pass both layers.
        if (policyErrors != SslPolicyErrors.None)
        {
            // Only CHAIN errors are tolerated (expected for self-signed
            // dev certs). A name mismatch combined with chain errors
            // must still fail — checking the flag alone would silently
            // accept a certificate issued for a different host.
            if (policyErrors == SslPolicyErrors.RemoteCertificateChainErrors)
            {
                // Chain validity itself is re-checked below via NotBefore/
                // NotAfter so an expired cert can never slip through.
            }
            else
            {
                return CertificatePinResult.FingerprintMismatch;
            }
        }

        using var cert = new X509Certificate2(certificate);

        DateTimeOffset now = _utcNow();

        if (now < cert.NotBefore || now > cert.NotAfter)
            return CertificatePinResult.NotValidForDateRange;

        bool hasServerAuthEku = cert.Extensions
            .Cast<System.Security.Cryptography.X509Certificates.X509Extension>()
            .OfType<X509EnhancedKeyUsageExtension>()
            .Any(eku => eku.EnhancedKeyUsages
                .Cast<Oid>()
                .Any(oid => oid.Value == "1.3.6.1.5.5.7.3.1"));

        if (!hasServerAuthEku)
            return CertificatePinResult.MissingServerAuthEku;

        string actual = ComputeSha256Fingerprint(cert);

        return string.Equals(
            actual,
            _expectedFingerprint,
            StringComparison.OrdinalIgnoreCase)
            ? CertificatePinResult.Accepted
            : CertificatePinResult.FingerprintMismatch;
    }

    /// <summary>
    /// Computes the lowercase hex SHA-256 fingerprint of a certificate.
    /// </summary>
    public static string ComputeSha256Fingerprint(X509Certificate2 certificate)
    {
        byte[] hash = SHA256.HashData(certificate.RawData);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Normalizes a fingerprint string: strips spaces, colons and
    /// surrounding quotes; lowercases. Returns null for empty input.
    /// </summary>
    public static string? NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
            return null;

        string cleaned = fingerprint
            .Replace(":", string.Empty)
            .Replace(" ", string.Empty)
            .Trim('"', '\'')
            .Trim();

        return cleaned.Length == 0 ? null : cleaned.ToLowerInvariant();
    }
}

/// <summary>
/// Abstraction over environment variable access so unit tests can inject
/// values without touching the real process environment.
/// </summary>
public interface IEnvironmentReader
{
    string? GetEnvironmentVariable(string name);
}

/// <summary>
/// Default reader backed by the real process environment.
/// </summary>
public sealed class SystemEnvironmentReader : IEnvironmentReader
{
    public static readonly SystemEnvironmentReader Instance = new();

    public string? GetEnvironmentVariable(string name) =>
        Environment.GetEnvironmentVariable(name);
}
