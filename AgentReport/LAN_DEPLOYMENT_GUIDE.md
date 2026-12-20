# LAN Deployment Guide (SecureChatApp)

This guide explains how to run SecureChatApp across machines on a private
LAN (e.g. a home or lab network) while **keeping every security control
intact**: TLS 1.2/1.3 only, certificate pinning, and authorization are
never weakened.

> Physical two-machine LAN testing has **NOT been verified** in this
> environment. All commands below are documented from the implementation
> and unit tests; follow section C to verify on your own network.

---

## A. Server machine

### A.1 Identify the LAN IP

```powershell
Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.IPAddress -notlike '127.*' -and $_.PrefixOrigin -ne 'WellKnown' } |
    Select-Object IPAddress, InterfaceAlias
```

Pick the address of the adapter connected to your LAN (e.g. `192.168.1.50`).
Prefer a **static IP or DHCP reservation** — if the IP changes, the
certificate SAN and every client's `CHATAPP_SERVER_HOST` must change too.

### A.2 Start PostgreSQL (local only)

PostgreSQL must run **on the server machine only** and must stay bound to
loopback. `docker-compose.yml` in this repository already maps
`127.0.0.1:5432:5432`:

```powershell
docker compose up -d
```

(Or use a local PostgreSQL service. Do **not** expose 5432 to the LAN.)

### A.3 Generate a LAN-compatible certificate

The dev certificate is loopback-only by default. Regenerate it with the
server's LAN IP in the SAN — this is always an **explicit** action:

```powershell
.\run-server.ps1 -ServerIP 192.168.1.50 -NewCert
```

- Optional extra DNS names: `-SanDns chatapp.lan`
- The script sets `CHATAPP_CERT_SAN_IPS` / `CHATAPP_CERT_SAN_DNS` and runs
  `PfxDiagnostic`, which keeps the loopback SANs and adds the requested
  entries.
- Regenerating changes the certificate fingerprint — every client must be
  reconfigured with the **new pin** afterwards.
- The script never silently replaces a certificate that lacks the
  requested SAN entries; it fails with instructions to re-run `-NewCert`.

### A.4 Apply migrations (first run only)

```powershell
.\run-server.ps1 -ServerIP 192.168.1.50 -ApplyMigrations
```

Migrations run **only** with this explicit flag.

### A.5 Start the server

```powershell
.\run-server.ps1 -ServerIP 192.168.1.50
```

The script builds, checks PostgreSQL, validates the certificate SAN,
computes and prints the **TLS pin** (SHA-256 of the public certificate),
starts only the server, and waits for port 5000 to open. Note the pin in
the summary — clients need it.

### A.6 Firewall (run once, as Administrator)

Restrict rules to your subnet and the Private profile — never `Any`:

```powershell
New-NetFirewallRule -DisplayName 'SecureChatApp chat 5000' -Direction Inbound -Protocol TCP -LocalPort 5000 -Action Allow -Profile Private -RemoteAddress 192.168.1.0/24
New-NetFirewallRule -DisplayName 'SecureChatApp files 5001' -Direction Inbound -Protocol TCP -LocalPort 5001 -Action Allow -Profile Private -RemoteAddress 192.168.1.0/24
```

---

## B. Client machine

### B.1 Prerequisites

- .NET 8 Desktop Runtime (framework-dependent publish), or nothing extra
  for a self-contained publish.
- Network reachability to the server on ports 5000 (chat) and 5001
  (transfer).

### B.2 Publish the WPF client (on the dev machine)

Framework-dependent (smaller, requires .NET 8 Desktop Runtime on clients):

```powershell
dotnet publish src/Chat.Client.Wpf -c Release -r win-x64 --self-contained false -o publish/client
```

Self-contained (no runtime install needed on clients):

```powershell
dotnet publish src/Chat.Client.Wpf -c Release -r win-x64 --self-contained true -o publish/client-selfcontained
```

Package contents to expect:

- `Chat.Client.Wpf.exe` (entry point)
- `Chat.Protocol.dll`, `Chat.Client.Infrastructure.dll`, and other
  project DLLs
- Twemoji emoji assets are embedded as WPF `Resource` items (compiled
  into the assembly) — no separate `Assets/Emoji` folder is required in
  the publish output.
- **No server secrets**: the package contains no PFX, no PFX password,
  no DB connection string, and no certificate private key.

Copy the publish folder to the client machine (USB/SCP/shared folder).

### B.3 Start the client

Using the helper script (from the repo root on the client machine, or
adapt the env vars for a published exe):

```powershell
.\run-client.ps1 -ServerHost 192.168.1.50 -TlsPin <pin-from-server>
```

- `-TlsPin` may be omitted if `certs/server.cer` is present next to the
  script — the pin is computed from it.
- The script sets `CHATAPP_SERVER_HOST` and `CHATAPP_TLS_PIN_SHA256` and
  starts the WPF client. It never touches PostgreSQL, the PFX, or the
  server process.

Manual equivalent (published exe, no script):

```powershell
$env:CHATAPP_SERVER_HOST = '192.168.1.50'
$env:CHATAPP_TLS_PIN_SHA256 = '<pin>'
.\Chat.Client.Wpf.exe
```

If `CHATAPP_SERVER_HOST` is unset or whitespace, the client defaults to
`127.0.0.1` (local testing).

---

## C. Connectivity verification

On the **server** machine:

```powershell
# Both listeners must be visible
netstat -ano | Select-String ':5000|:5001'

# PostgreSQL must be loopback-only
netstat -ano | Select-String ':5432'
```

On a **client** machine (PowerShell):

```powershell
# Chat channel reachable
Test-NetConnection 192.168.1.50 -Port 5000

# Transfer channel reachable
Test-NetConnection 192.168.1.50 -Port 5001

# PostgreSQL must NOT be reachable remotely (TcpTestSucceeded: False)
Test-NetConnection 192.168.1.50 -Port 5432
```

Then, end to end:

1. Start the client with the server host + pin.
2. Register/login (TLS handshake must succeed — a pin or SAN mismatch
   fails closed with a TLS error, never a plaintext fallback).
3. Send a chat message between two accounts on two machines.
4. Transfer a file between the two machines.

---

## D. Troubleshooting

| Symptom | Likely cause | Fix |
|---|---|---|
| Client cannot connect at all | Wrong `CHATAPP_SERVER_HOST`, server down, or firewall | Verify the IP, `netstat` on the server, firewall rules (section A.6) |
| Worked yesterday, fails today | DHCP gave the server a new IP | Reserve the IP; regenerate cert with `-NewCert`; update clients |
| `Test-NetConnection` fails on both ports | Windows Firewall / router client isolation | Check firewall profile (Private vs Public); some Wi-Fi APs isolate clients — disable isolation on the AP |
| TLS error mentioning hostname/SAN | Certificate does not cover the dialed host | Re-run `.\run-server.ps1 -ServerIP <ip> -NewCert`, then update the pin on clients |
| TLS pin mismatch error | Pin copied wrong, or cert was regenerated | Re-copy the pin from the server summary (64 hex chars, no colons) |
| `dotnet` runtime error on client | Missing .NET 8 Desktop Runtime | Install the runtime, or use the self-contained publish |
| Missing DLLs / assets on client | Incomplete copy of the publish folder | Re-copy the whole publish output folder |

**Never** work around TLS failures by disabling certificate validation,
weakening the pin check, or switching to plaintext — fix the certificate
SAN or the pin instead.
