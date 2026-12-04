# M2 TLS Development Certificate Pinning Report

**Task:** Implement secure development-only TLS certificate pinning (user decision after certificate inspection review).
**Date:** 2026-12-04
**Branch:** `userGUIdev`

## 1. Background

During the M2 Final Smoke Test, the WPF client rejected the self-signed server
certificate (`CN=localhost`, thumbprint
`DB8007804784D1B614A64E7E2805C89A85E13339`) because it was not trusted by the
OS certificate store. An attempt to import it into `CurrentUser\Root` triggered
the Windows security warning dialog, which the user canceled.

After a full certificate inspection (subject, issuer, SAN, validity, Basic
Constraints `CA=False`, Key Usage, Server Authentication EKU — all verified),
the user decided **against** installing the certificate into the Windows
Trusted Root store and requested **development-only certificate pinning**
instead.

## 2. Security Design

### Invariants preserved

| Requirement | Implementation |
|---|---|
| Production validation unchanged | When `CHATAPP_TLS_PIN_SHA256` is **not** set, `TlsChatConnection` passes `RemoteCertificateValidationCallback = null` to `SslStream` — byte-for-byte identical to the previous OS-only validation path. The pinning class is never invoked. |
| Development-only mode | Pinning activates **only** when the environment variable is present and non-empty. |
| SHA-256 fingerprint | `SHA256.HashData(certificate.RawData)`, lowercase hex, 64 chars. |
| No hardcoded fingerprints/keys | Fingerprint read exclusively from the environment variable `CHATAPP_TLS_PIN_SHA256` at connection construction. Nothing pinned in source. |
| Hostname validation | Callback compares the SNI/target host against the expected host (`localhost`); mismatch → reject. |
| Validity period | Explicit `NotBefore`/`NotAfter` check against current UTC time; expired or not-yet-valid → reject. |
| Server Authentication EKU | Certificate must contain OID `1.3.6.1.5.5.7.3.1`; missing → reject. |
| Fingerprint match | Final gate; any mismatch → reject. |
| Reject unexpected certificates | All checks are fail-closed: null certificate, null host, OS policy errors (other than self-signed chain errors, which are re-verified via the explicit validity check) all reject. |
| No unconditional bypass | There is no code path that returns `true` without completing every configured check. |

### Defense in depth

Even in development mode, the OS chain validation still runs first
(`SslPolicyErrors` is evaluated). A pinned certificate must satisfy **both**
the OS layer (with the expected self-signed chain-error tolerance) and the
explicit pin checks. An attacker presenting a different self-signed
certificate for `localhost` fails the fingerprint check.

## 3. Changed Files

| File | Change |
|---|---|
| `src/Chat.Client.Infrastructure/DevCertificatePinning.cs` | **New.** `DevCertificatePinning` validator (hostname, validity, EKU, SHA-256 fingerprint), `CertificatePinResult` enum, `IEnvironmentReader` abstraction for testability, `SystemEnvironmentReader` default. |
| `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | Optional constructor accepting a pinned fingerprint; default constructor reads `CHATAPP_TLS_PIN_SHA256`; `RemoteCertificateValidationCallback` wired only when a pin is configured. |
| `Tests/UnitTests/Chat.Client.Tests/DevCertificatePinningTests.cs` | **New.** 16 unit tests, all certificates generated in memory (no sockets, no files, no real environment mutation). |

## 4. Usage (development)

```powershell
# Compute the fingerprint of the generated dev certificate:
$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2('certs\server.cer')
[System.Security.Cryptography.SHA256]::HashData($cert.RawData) |
  ForEach-Object { $_.ToString('x2') } | Join-String   # or Convert.ToHexString

# Set before launching the WPF client:
$env:CHATAPP_TLS_PIN_SHA256 = '<64-hex-fingerprint>'
dotnet run --project src/Chat.Client.Wpf
```

Production deployments simply do not set the variable.

## 5. Test Evidence

### Build

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true
Build succeeded.
```

(One transient failure during development: `SslPolicyErrors` missing using
directive — fixed; and MSB3027 file locks from the running Chat.Server
process PID 51776 — resolved by stopping the server before rebuild.)

### Unit tests (new)

```
dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj
  --no-build --filter "FullyQualifiedName~DevCertificatePinningTests"
Passed!  - Failed: 0, Passed: 16, Skipped: 0, Total: 16
```

Coverage of the required scenarios:

| Required case | Test |
|---|---|
| Correct fingerprint accepted | `CorrectFingerprint_IsAccepted` |
| Incorrect fingerprint rejected | `IncorrectFingerprint_IsRejected` |
| Expired certificate rejected | `ExpiredCertificate_IsRejected`, `NotYetValidCertificate_IsRejected` |
| Wrong hostname rejected | `WrongHostname_IsRejected` |
| Production validation unchanged | `NoPinConfigured_PolicyErrorsNone_IsAccepted`, `NoPinConfigured_PolicyErrorsPresent_IsRejected` |
| EKU enforced | `MissingServerAuthEku_IsRejected` |
| Fail-closed edges | `NullCertificate_IsRejected`, `NullHost_IsRejected`, `EmptyPinConfiguration_FailsClosed` |
| Fingerprint normalization | `FingerprintNormalization_HandlesColonsSpacesAndCase`, `ComputeSha256Fingerprint_MatchesKnownVector` |
| Environment configuration | `ReadPinnedFingerprint_ReturnsValue_WhenSet`, `..._ReturnsNull_WhenUnset`, `..._ReturnsNull_WhenWhitespace` |

### Full suite

```
dotnet test ChatApp.sln --no-build
  Chat.Client.Tests.dll    Passed!  Failed: 0, Passed:  30
  Chat.Protocol.Test.dll   Passed!  Failed: 0, Passed:  30
  Chat.Server.Tests.dll    Passed!  Failed: 0, Passed: 139
  (with CHATAPP_TEST_DB set to the securechat_test connection string)
```

**Total: 199/199 passed.**

## 6. Commits

| Commit | File |
|---|---|
| `5dd6536` | `src/Chat.Client.Infrastructure/DevCertificatePinning.cs` |
| `fc27617` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `d6838cb` | `Tests/UnitTests/Chat.Client.Tests/DevCertificatePinningTests.cs` |

## 7. Remaining Risks

- The pinned fingerprint must be regenerated whenever `certs/server.pfx` is
  regenerated (certificates are created fresh by `PfxDiagnostic`); a stale pin
  causes an intentional, explicit connection failure — never a silent fallback.
- The expected host is fixed to `localhost` in `TlsChatConnection`; connecting
  to a remote dev server by IP would require extending the constructor. Out of
  scope for this milestone (WPF client hardcodes `127.0.0.1:5000`).
- `CurrentUser\Root` remains untouched; the certificate inspection report's
  Option A (store install) was explicitly rejected by the user.

## 8. Next Step

TLS validation tests pass (16/16 pinning tests, 199/199 total). The M2 Final
Smoke Test resumes with the pin configured via `CHATAPP_TLS_PIN_SHA256`.
No M3 work is started.
