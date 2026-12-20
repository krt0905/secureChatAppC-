# M7 Fix Report — LAN Certificate Regeneration Startup Bug

## Symptom

```
.\run-server.ps1 -ServerIP 10.66.186.200 -NewCert
...
Certificate lacks the requested SAN entries. Re-run with -NewCert
```

`-NewCert` was supplied, yet the script still threw and refused to regenerate.

## Root causes found

### 1. Script bug (primary): throw-before-regenerate

The missing-SAN check in `run-server.ps1` threw **unconditionally** whenever the
existing certificate lacked a requested SAN entry — *before* the `-NewCert`
generation block was ever reached. Case B (existing cert + missing SAN +
`-NewCert`) was therefore impossible.

### 2. Test-only bug: Windows TLS 1.3 ephemeral key (bonus finding)

`LanDeploymentConfigTests.CreateSelfSigned` used
`CertificateRequest.CreateSelfSigned(...)` directly. On Windows, TLS 1.3
handshakes with such an RSA key fail with
`AuthenticationException: the platform does not support ephemeral keys`,
so the client saw EOF. Production code was never affected (PfxDiagnostic
exports to PFX files on disk, which materializes the key).

### 3. Security hole in DevCertificatePinning (bonus finding, real bug)

`DevCertificatePinning.Validate` tolerated policy errors with the flag check
`(policyErrors & SslPolicyErrors.RemoteCertificateChainErrors) != 0`.
A self-signed certificate issued for a **different host** produces
`RemoteCertificateNameMismatch | RemoteCertificateChainErrors` — the
ChainErrors flag was set, so the check passed, and because the fingerprint
matched the pin, the certificate was **accepted** despite the name mismatch.
Isolated repro confirmed: callback received
`errors=RemoteCertificateNameMismatch, RemoteCertificateChainErrors` and the
old logic returned Accepted.

## Fixes

### run-server.ps1 — Cases A–D

- **Case A** (existing cert, missing SAN, no `-NewCert`): red error + explicit
  regeneration instructions, then throw (unchanged behavior, now reachable).
- **Case B** (existing cert, missing SAN, `-NewCert` supplied): yellow warning
  + "regenerating the certificate below", does NOT throw.
- **Case C** (existing cert covers all SANs): green confirmation, reuse.
- **Case D** (no cert): throws unless `-NewCert` supplied.

After generation, a NEW validation block re-reads the SANs via
`Get-CertSanEntries $CerPath` and verifies every requested IP/DNS entry is
present; otherwise it throws
`Regenerated certificate still lacks requested SAN entries: ...`. A failed
regeneration never reaches startup. Generation now passes the output dir:
`dotnet run --project src/PfxDiagnostic --no-build -- $CertDir`.

### src/PfxDiagnostic/Program.cs

Output directory now taken from the first CLI argument
(`args.Length > 0 ? args[0] : "certs"`), enabling isolated verification
without touching the real `certs/` directory.

### src/Chat.Client.Infrastructure/DevCertificatePinning.cs

```csharp
// BEFORE (lenient — accepted name-mismatch + chain-error combos):
if ((policyErrors & SslPolicyErrors.RemoteCertificateChainErrors) != 0) { /* tolerate */ }

// AFTER (exact match — only pure chain errors tolerated):
if (policyErrors == SslPolicyErrors.RemoteCertificateChainErrors) { /* tolerate */ }
else { return CertificatePinResult.FingerprintMismatch; }
```

### Tests/UnitTests/Chat.Client.Tests/LanDeploymentConfigTests.cs

- `CreateSelfSigned` now performs a PFX round-trip
  (`Export(Pfx)` → `new X509Certificate2(pfx, pw)`) to materialize the RSA key
  for Windows TLS 1.3.
- `TlsLoopbackServer` gained a `ServerError` diagnostic property and a 500 ms
  post-handshake delay so handshake failures surface deterministically.

## Verification (isolated — real certs/ and real DB never touched)

Script-level, in temp dir `%TEMP%\scapp-cert-test-*\certs`:

| Check | Result |
|---|---|
| Baseline cert SAN | `DNS Name=localhost, IP Address=127.0.0.1, IP Address=::1` |
| Regen with `CHATAPP_CERT_SAN_IPS=10.66.186.200` | adds `IP Address=10.66.186.200`, loopback preserved |
| Pin stable on re-read (reuse without `-NewCert`) | yes — same SHA-256 |
| Temp dirs cleaned | yes |

Automated tests:

| Suite | Command | Result |
|---|---|---|
| Focused LAN tests | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~LanDeploymentConfigTests"` | **10/10 passed** (was 8/10: 2 EOF, then 2 "No exception was thrown") |
| Full Chat.Client.Tests | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | **128/128 passed** |
| Chat.Protocol.Tests | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | **73/73 passed** |
| Chat.Server.Tests | `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` | 614 passed / 458 failed — **pre-existing**: all failures are `CHATAPP_TEST_DB not set; PostgreSQL integration tests skipped` (verified identical with the fix stashed) |

### `-NewCert -ApplyMigrations` compatibility (code inspection only)

Both are independent `[switch]` parameters. Migrations run in Step 4 **before**
the certificate check in Step 5/6/7, so combining them works: migrations are
applied first, then the certificate is regenerated. If PostgreSQL is
unreachable with `-ApplyMigrations`, the script throws early
(`Cannot apply migrations without a reachable database.`). No flag
interference. Not executed against the real database.

## Changed files / commits

| Commit | File |
|---|---|
| (see git log) | `run-server.ps1` |
| (see git log) | `src/PfxDiagnostic/Program.cs` |
| (see git log) | `src/Chat.Client.Infrastructure/DevCertificatePinning.cs` |
| (see git log) | `Tests/UnitTests/Chat.Client.Tests/LanDeploymentConfigTests.cs` |
| (see git log) | `AgentReport/LAN_DEPLOYMENT_CERT_FIX_REPORT.md` (this report) |

Unrelated working-tree changes left unstaged:
`Tests/ManualDiagnostics/FullPickerCrashCheck/FullPickerCrashCheck.csproj`
(line endings), untracked audit/export files
(`AgentReport/CODEBASE_EXPORT.md`, `AgentReport/FileCommitAudit/`,
`AgentReport/GitHistoryAudit/`, `AgentReport/LAN_DEPLOYMENT_INVESTIGATION.md`,
`AgentReport/NotificationAudit/`, `CODEBASE_EXPORT.md`,
`Tools/FileCommitAudit/`, `Tools/GitHistoryAudit/`).

## How to use (exact next commands)

Server machine:

```powershell
.\run-server.ps1 -ServerIP 10.66.186.200 -NewCert
```

Note the printed **TLS PIN** — it CHANGES after regeneration. Every client
must be reconfigured:

```powershell
.\run-client.ps1 -ServerHost 10.66.186.200 -TlsPin <new-pin>
```

## Remaining risks / not verified

- Physical LAN testing (real client on another machine connecting to
  10.66.186.200) was NOT performed — user self-tests.
- The 458 Chat.Server.Tests failures are pre-existing DB-gated skips/failures
  (`CHATAPP_TEST_DB` unset); not addressed here per task scope.
- Regenerating a certificate invalidates the old pin by design; clients that
  are not updated will fail closed (expected, fail-closed pinning).
