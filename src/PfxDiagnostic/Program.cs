
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// Optional output directory: first command-line argument. Defaults to
// "certs" relative to the current working directory. An explicit
// directory lets scripts/tests generate into isolated temporary paths
// without touching the real certificate files.
string outputDirectory = args.Length > 0
    ? Path.GetFullPath(args[0])
    : Path.GetFullPath("certs");
Directory.CreateDirectory(outputDirectory);

string pfxPath = Path.Combine(outputDirectory, "server.pfx");
string cerPath = Path.Combine(outputDirectory, "server.cer");

// LAN deployment (M7): additional SAN entries are read from the
// environment so the certificate can be valid for the server's LAN
// IP address (and optional DNS names) without touching source code.
//   CHATAPP_CERT_SAN_IPS : comma-separated IPv4/IPv6 addresses
//   CHATAPP_CERT_SAN_DNS : comma-separated DNS names
// Invalid input FAILS EXPLICITLY — nothing is silently ignored, and
// an IP address is never downgraded to a DNS SAN entry.
string[] extraSanIps = ReadSanEntries(
    "CHATAPP_CERT_SAN_IPS", ValidateSanIp);
string[] extraSanDns = ReadSanEntries(
    "CHATAPP_CERT_SAN_DNS", ValidateSanDns);

using RSA rsa = RSA.Create(2048);

var request = new CertificateRequest(
    "CN=localhost",
    rsa,
    HashAlgorithmName.SHA256,
    RSASignaturePadding.Pkcs1);

request.CertificateExtensions.Add(
    new X509BasicConstraintsExtension(
        certificateAuthority: false,
        hasPathLengthConstraint: false,
        pathLengthConstraint: 0,
        critical: true));

request.CertificateExtensions.Add(
    new X509KeyUsageExtension(
        X509KeyUsageFlags.DigitalSignature |
        X509KeyUsageFlags.KeyEncipherment,
        critical: true));

request.CertificateExtensions.Add(
    new X509EnhancedKeyUsageExtension(
        new OidCollection
        {
            new Oid("1.3.6.1.5.5.7.3.1") // Server Authentication
        },
        critical: true));

var san = new SubjectAlternativeNameBuilder();
san.AddDnsName("localhost");
san.AddIpAddress(System.Net.IPAddress.Loopback);
san.AddIpAddress(System.Net.IPAddress.IPv6Loopback);

// Additional LAN entries (validated above; loopback entries are
// always preserved first).
foreach (string dns in extraSanDns)
{
    san.AddDnsName(dns);
}

foreach (string ip in extraSanIps)
{
    san.AddIpAddress(IPAddress.Parse(ip));
}

request.CertificateExtensions.Add(san.Build());

using X509Certificate2 certificate = request.CreateSelfSigned(
    DateTimeOffset.UtcNow.AddMinutes(-5),
    DateTimeOffset.UtcNow.AddYears(1));

string pfxPassword = Convert.ToBase64String(
    RandomNumberGenerator.GetBytes(24));

byte[] pfxBytes = certificate.Export(
    X509ContentType.Pfx,
    pfxPassword);

byte[] cerBytes = certificate.Export(
    X509ContentType.Cert);

File.WriteAllBytes(pfxPath, pfxBytes);
File.WriteAllBytes(cerPath, cerBytes);

Console.WriteLine("Certificate created successfully.");
Console.WriteLine($"PFX: {pfxPath}");
Console.WriteLine($"CER: {cerPath}");
Console.WriteLine($"PFX password: {pfxPassword}");
if (extraSanIps.Length > 0 || extraSanDns.Length > 0)
{
    Console.WriteLine(
        $"Additional SAN entries: " +
        $"DNS=[{string.Join(", ", extraSanDns)}] " +
        $"IP=[{string.Join(", ", extraSanIps)}]");
}
Console.WriteLine("Store the password securely; do not commit it to source control.");

/// <summary>
/// Reads a comma-separated SAN list from the environment, trims each
/// entry, drops empty entries, and validates every entry with the
/// supplied validator. Invalid input throws — invalid SAN
/// configuration is never silently ignored.
/// </summary>
static string[] ReadSanEntries(
    string variableName, Func<string, string> validate)
{
    string? raw = Environment.GetEnvironmentVariable(variableName);

    if (string.IsNullOrWhiteSpace(raw))
        return [];

    string[] entries = raw
        .Split(',', StringSplitOptions.RemoveEmptyEntries |
            StringSplitOptions.TrimEntries)
        .Select(validate)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    return entries;
}

/// <summary>
/// Validates one SAN IP entry. Returns the canonical parsed string.
/// Throws on invalid input — an IP is never treated as a DNS name.
/// </summary>
static string ValidateSanIp(string entry)
{
    if (!System.Net.IPAddress.TryParse(entry, out System.Net.IPAddress? parsed))
    {
        throw new InvalidOperationException(
            $"Invalid CHATAPP_CERT_SAN_IPS entry '{entry}': " +
            "not a valid IP address.");
    }

    return parsed.ToString();
}

/// <summary>
/// Validates one SAN DNS entry: letters, digits, hyphens and dots,
/// no leading/trailing hyphen or dot, each label 1-63 chars.
/// Throws on invalid input.
/// </summary>
static string ValidateSanDns(string entry)
{
    if (entry.Length is < 1 or > 253 ||
        entry.StartsWith('-') || entry.StartsWith('.') ||
        entry.EndsWith('-') || entry.EndsWith('.') ||
        entry.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
    {
        throw new InvalidOperationException(
            $"Invalid CHATAPP_CERT_SAN_DNS entry '{entry}': " +
            "not a valid DNS name.");
    }

    return entry.ToLowerInvariant();
}
