# LAN Deployment Support — Task Report

**Branch:** `milestone7` · **Date:** 2026-12-21

## Requirement

Implement LAN deployment support (10 sections):
1. `CHATAPP_SERVER_HOST` in the WPF client
2. LAN-compatible certificate generation (`CHATAPP_CERT_SAN_IPS` / `CHATAPP_CERT_SAN_DNS`)
3. Preserve TLS security (no weakening, no silent cert replacement)
4. `run-server.ps1`
5. `run-client.ps1`
6. docker-compose loopback-only PostgreSQL port
7. Documented `dotnet publish`
8. Focused tests
9. `AgentReport/LAN_DEPLOYMENT_GUIDE.md`
10. One-file-per-commit delivery + this report

## Existing-code touchpoints

- `src/Chat.Client.Wpf/MainWindow.xaml.cs` — hardcoded `127.0.0.1` dial host
- `src/PfxDiagnostic/Program.cs` — loopback-only dev certificate
- `src/Chat.Client.Infrastructure/TlsChatConnection.cs`, `FileTransferClient.cs` — TLS pinning used the dialed host
- `docker-compose.yml` — PostgreSQL port published on all interfaces
- `run-client.ps1` — local-only launcher

## Implementation

### 1. `CHATAPP_SERVER_HOST` (MainWindow.xaml.cs)
`ResolveServerHost()` reads `CHATAPP_SERVER_HOST`; unset/whitespace falls
back to `127.0.0.1`. `GetConnectionAsync` dials the resolved host.

### 2. LAN certificate SANs (PfxDiagnostic/Program.cs)
Reads `CHATAPP_CERT_SAN_IPS` / `CHATAPP_CERT_SAN_DNS` (comma-separated,
validated, deduplicated). Loopback SANs are preserved first; extra DNS
then IP entries appended. Invalid entries throw. No silent behavior.

### 3. TLS policy preserved (TlsChatConnection.cs, FileTransferClient.cs)
Both classes gained an optional `tlsHost` parameter: the TCP dial host
and the TLS pinning/SAN validation host can differ. This lets a client
dial `192.168.1.50` while validating the certificate against the LAN DNS
name. Pinning remains fail-closed (hostname match, self-signed chain
tolerance, date range, Server-Auth EKU, SHA-256 fingerprint). No policy
was weakened.

### 4. `run-server.ps1` (new)
Mandatory `-ServerIP` (rejects loopback), optional `-SanDns`, `-NewCert`,
`-ApplyMigrations`, `-TransferPort`, `-SkipBuild`. Validates config,
builds server + PfxDiagnostic, checks local PostgreSQL, applies
migrations only when explicitly requested, detects missing SAN entries in
the existing certificate and **fails with instructions** (never silently
regenerates), generates a LAN cert only with `-NewCert`, computes and
prints the SHA-256 pin, starts only the server, waits for port 5000, and
prints a summary with the client command and subnet-restricted firewall
rules. DB password resolution: `CHATAPP_DB` > `CHATAPP_DB_PASSWORD` >
secure prompt; secrets are never printed. `Resolve-DbConnectionString` is
defined before first use (PowerShell executes statements in order).

### 5. `run-client.ps1` (replaced)
`-ServerHost` (default `127.0.0.1`), `-TlsPin` (falls back to computing
from `certs/server.cer`; validated as 64 hex chars). Sets
`CHATAPP_SERVER_HOST` + `CHATAPP_TLS_PIN_SHA256` and starts the client.
Never touches PostgreSQL, the PFX, or the server.

### 6. docker-compose.yml
Port mapping changed to `127.0.0.1:5432:5432` (loopback-only; volume
preserved; `docker compose up -d` recreates the container).

### 7. `dotnet publish` (documented in the guide)
Framework-dependent and self-contained commands for
`src/Chat.Client.Wpf` (win-x64); package contents verified in the guide
(entry point `Chat.Client.Wpf.exe`, project DLLs, embedded Twemoji
resources, **no server secrets**).

### 8. Focused tests (LanDeploymentConfigTests.cs, new)
10 tests: 4 for `CHATAPP_SERVER_HOST` resolution (unset/whitespace →
loopback; IP/DNS trimmed) and 6 TLS tests against an in-memory TLS
loopback listener with self-signed certs — correct pin + matching SAN
accepted (control + transfer), wrong pin rejected, correct pin with SAN
mismatch rejected. All reads/writes timeout-bounded; no files, no real
network, no database.

### 9. `AgentReport/LAN_DEPLOYMENT_GUIDE.md` (new)
Sections: A server machine (LAN IP, PostgreSQL, cert, migrations, server
start, firewall), B client machine (runtime, publish, launch), C
connectivity verification (netstat, Test-NetConnection, 5432 must NOT be
reachable remotely, end-to-end chat + file transfer), D troubleshooting
table. Security workarounds (disabling validation) are explicitly
forbidden.

## Build results

```
dotnet build Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj -p:EnableWindowsTargeting=true
→ BUILD_EXIT=0 (green)
```

## Tests

```
dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~LanDeploymentConfigTests"
→ Total: 10, Passed: 8, Failed: 2 (before final fix)
```

The 2 accept tests failed with `IOException: Received an unexpected EOF
or 0 bytes from the transport stream`: the TLS 1.3 server helper disposed
the stream immediately after its handshake, racing the client's
handshake (post-handshake session tickets). Fix: hold the server
connection open 500 ms after `AuthenticateAsServerAsync`.

> **NOTE:** The final re-run of the focused suite after this fix was
> **not executed** (the build/test command was cancelled by the user, who
> opted to test personally). Expected result: 10/10, but this is
> **NOT VERIFIED** in this session.

## Physical LAN testing

**NOT VERIFIED** — no second machine was available. Follow
`AgentReport/LAN_DEPLOYMENT_GUIDE.md` section C to verify.

## Commits (one file per commit)

| Commit | File |
|---|---|
| `f46237e` | Tests/UnitTests/Chat.Client.Tests/LanDeploymentConfigTests.cs |
| `85cc1d6` | src/Chat.Client.Wpf/MainWindow.xaml.cs |
| `507d158` | src/Chat.Client.Wpf/Chat.Client.Wpf.csproj |
| `bc16f1b` | src/PfxDiagnostic/Program.cs |
| `09f7ada` | run-server.ps1 |
| `ce14b27` | run-client.ps1 |
| `d78018d` | docker-compose.yml |
| `d0a8166` | src/Chat.Client.Infrastructure/TlsChatConnection.cs |
| `ff682de` | src/Chat.Client.Infrastructure/FileTransferClient.cs |
| `2c5d768` | Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj |
| `31b2c74` | AgentReport/LAN_DEPLOYMENT_GUIDE.md |
| *(this commit)* | AgentReport/LAN_DEPLOYMENT_SUPPORT_REPORT.md |

## Deliberately left uncommitted (unrelated / prior tasks)

- `AgentReport/LAN_DEPLOYMENT_INVESTIGATION.md` (created under the
  read-only investigation task's "do not commit" instruction)
- `Tests/ManualDiagnostics/FullPickerCrashCheck/FullPickerCrashCheck.csproj`
  (pre-existing line-ending diff)
- Untracked: `CODEBASE_EXPORT.md`, `AgentReport/CODEBASE_EXPORT.md`,
  `AgentReport/FileCommitAudit/`, `AgentReport/GitHistoryAudit/`,
  `AgentReport/NotificationAudit/`, `Tools/FileCommitAudit/`,
  `Tools/GitHistoryAudit/`

## Remaining risks

1. Focused test suite re-run after the EOF fix is **NOT VERIFIED** — run:
   `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~LanDeploymentConfigTests"`
2. Physical LAN behavior (firewall, Wi-Fi client isolation, DHCP changes)
   untested — see guide section C/D.
3. `run-server.ps1` was syntax-checked (PSParser: PARSE OK) but not
   executed end-to-end against a live PostgreSQL/cert setup.
4. No milestone-wide regression run (per task scope).
