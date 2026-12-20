# =============================================================================
# SecureChatApp - LAN server startup script
# =============================================================================
# Usage:
#   .\run-server.ps1 -ServerIP 192.168.1.50
#   .\run-server.ps1 -ServerIP 192.168.1.50 -NewCert
#   .\run-server.ps1 -ServerIP 192.168.1.50 -SanDns chatapp.lan -TransferPort 5001
#   .\run-server.ps1 -ServerIP 192.168.1.50 -ApplyMigrations
#
# What it does:
#   1. Validates configuration (ServerIP, SanDns, TransferPort)
#   2. Builds the server + certificate diagnostic projects
#   3. Checks local PostgreSQL connectivity
#   4. Applies EF migrations ONLY with -ApplyMigrations
#   5. Generates a LAN-compatible certificate ONLY with -NewCert
#   6. Detects whether the existing certificate covers the requested
#      SAN entries; if not, explains that explicit regeneration
#      (-NewCert) is required and does NOT silently replace it
#   7. Computes and displays the public certificate SHA-256 pin
#   8. Starts ONLY the server (no WPF clients)
#   9. Prints the expected client host and both listening ports
#
# Prerequisites:
#   - .NET 8 SDK, dotnet-ef tool (for -ApplyMigrations)
#   - PostgreSQL on localhost:5432 (this machine only)
# =============================================================================
param(
    # LAN IP (or DNS name) clients will dial. Required.
    [Parameter(Mandatory = $true)]
    [string]$ServerIP,

    # Optional additional DNS SAN names (comma-separated).
    [string]$SanDns = '',

    # Regenerate the certificate (explicit user action required).
    [switch]$NewCert,

    # Apply EF migrations (explicit user action required).
    [switch]$ApplyMigrations,

    # Optional transfer port override (default 5001).
    [ValidateRange(1, 65535)]
    [int]$TransferPort = 0,

    # Skip the build step.
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

# -----------------------------------------------------------------------------
# Configuration - adjust to your environment (same defaults as run-dev.ps1)
# -----------------------------------------------------------------------------
$DbHost     = 'localhost'
$DbPort     = 5432
$DbName     = 'securechat_dev'
$DbUser     = 'postgres'
# Priority: CHATAPP_DB env (full connection string) > CHATAPP_DB_PASSWORD > prompt.
# Passwords are never printed.
$RepoRoot   = $PSScriptRoot
$CertDir         = Join-Path $RepoRoot 'certs'
$PfxPath         = Join-Path $CertDir 'server.pfx'
$CerPath         = Join-Path $CertDir 'server.cer'
$PfxPasswordFile = Join-Path $CertDir 'pfx-password.txt'
$StorageRoot     = Join-Path $RepoRoot 'server-storage'

Set-Location $RepoRoot

function Write-Step($message) {
    Write-Host ""
    Write-Host "==> $message" -ForegroundColor Cyan
}

# -----------------------------------------------------------------------------
# Helper: build the DB connection string without printing secrets.
# Defined here (before first use in Step 4 / Step 9) because PowerShell
# executes script statements in order - a function must be defined before
# the line that calls it runs.
# Priority: CHATAPP_DB env (full connection string) > CHATAPP_DB_PASSWORD > prompt.
# -----------------------------------------------------------------------------
function Resolve-DbConnectionString {
    if ($env:CHATAPP_DB) { return $env:CHATAPP_DB }

    $dbPassword = $env:CHATAPP_DB_PASSWORD
    if (-not $dbPassword) {
        $secure = Read-Host 'PostgreSQL password' -AsSecureString
        $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
        try { $dbPassword = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
        finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    }

    return "Host=$DbHost;Port=$DbPort;Database=$DbName;Username=$DbUser;Password=$dbPassword"
}

# -----------------------------------------------------------------------------
# Step 1: Validate configuration
# -----------------------------------------------------------------------------
Write-Step 'Validating configuration'

$ServerIP = $ServerIP.Trim()
if ([string]::IsNullOrWhiteSpace($ServerIP)) {
    throw 'ServerIP must not be empty.'
}

# Accept an IPv4/IPv6 address or a DNS name; resolve what kind it is.
$ServerIpKind = 'Dns'
$parsedIp = $null
if ([System.Net.IPAddress]::TryParse($ServerIP, [ref]$parsedIp)) {
    if ($parsedIp.Equals([System.Net.IPAddress]::Loopback) -or
        $parsedIp.Equals([System.Net.IPAddress]::IPv6Loopback)) {
        throw 'ServerIP must be a LAN address, not loopback (use run-dev.ps1 for local testing).'
    }
    $ServerIpKind = 'Ip'
}

# Extra SAN IPs: the ServerIP itself (when it is an IP) plus any the
# caller supplied via $SanIps (rarely needed; ServerIP is the norm).
$sanIps = @()
if ($ServerIpKind -eq 'Ip') { $sanIps += $ServerIP }

$sanDnsList = @()
foreach ($entry in ($SanDns -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
    if ($entry -notmatch '^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*$') {
        throw "Invalid DNS name in -SanDns: '$entry'."
    }
    if ([System.Net.IPAddress]::TryParse($entry, [ref]$null)) {
        throw "Entry '$entry' in -SanDns looks like an IP address - pass IPs via the certificate IP SAN instead."
    }
    $sanDnsList += $entry.ToLowerInvariant()
}

Write-Host "Server host (clients dial this): $ServerIP  [$ServerIpKind]" -ForegroundColor Green
if ($sanDnsList.Count -gt 0) {
    Write-Host "Additional DNS SAN entries: $($sanDnsList -join ', ')" -ForegroundColor Green
}

# -----------------------------------------------------------------------------
# Step 2: Build server + diagnostic projects
# -----------------------------------------------------------------------------
if (-not $SkipBuild) {
    Write-Step 'Building server and certificate diagnostic projects'

    dotnet build src/Chat.Server/Chat.Server.csproj -p:EnableWindowsTargeting=true --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Server build FAILED.' }

    dotnet build src/PfxDiagnostic/PfxDiagnostic.csproj -p:EnableWindowsTargeting=true --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'PfxDiagnostic build FAILED.' }

    Write-Host 'Build succeeded.' -ForegroundColor Green
}
else {
    Write-Step 'Skipping build (-SkipBuild)'
}

# -----------------------------------------------------------------------------
# Step 3: PostgreSQL connectivity (local only)
# -----------------------------------------------------------------------------
Write-Step 'Checking local PostgreSQL connectivity'

$pgReady = $false
try {
    $tcp = New-Object System.Net.Sockets.TcpClient
    $tcp.Connect($DbHost, $DbPort)
    $tcp.Close()
    $pgReady = $true
    Write-Host "PostgreSQL is reachable on ${DbHost}:${DbPort}." -ForegroundColor Green
}
catch {
    Write-Host "PostgreSQL is NOT reachable on ${DbHost}:${DbPort}." -ForegroundColor Yellow
    Write-Host 'Start PostgreSQL (docker compose up -d, or the local service) and re-run.' -ForegroundColor Yellow
    if ($ApplyMigrations) { throw 'Cannot apply migrations without a reachable database.' }
}

# -----------------------------------------------------------------------------
# Step 4: Migrations - ONLY when explicitly requested
# -----------------------------------------------------------------------------
if ($ApplyMigrations) {
    Write-Step "Applying EF migrations to $DbName (explicit request)"

    if (-not (Get-Command dotnet-ef -ErrorAction SilentlyContinue)) {
        Write-Host 'dotnet-ef not found - installing...'
        dotnet tool install --global dotnet-ef
        if ($LASTEXITCODE -ne 0) { throw 'dotnet-ef install failed.' }
        $env:PATH = [System.Environment]::GetEnvironmentVariable('PATH', 'User')
    }

    $env:CHATAPP_DB = Resolve-DbConnectionString
    dotnet ef database update `
        --project src/Chat.Server.Infrastructure `
        --startup-project src/Chat.Server.Infrastructure
    if ($LASTEXITCODE -ne 0) { throw 'EF migrations FAILED.' }
    Write-Host 'Database is up to date.' -ForegroundColor Green
}
else {
    Write-Step 'Skipping migrations (pass -ApplyMigrations to apply)'
}

# -----------------------------------------------------------------------------
# Step 5/6/7: Certificate - generate ONLY with -NewCert; detect missing SAN
# -----------------------------------------------------------------------------
Write-Step 'Checking TLS certificate'

function Get-CertSanEntries([string]$cerPath) {
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($cerPath)
    try {
        $sanExt = $cert.Extensions |
            Where-Object { $_.Oid.FriendlyName -eq 'Subject Alternative Name' }
        if (-not $sanExt) { return @() }
        # Format: "DNS Name=localhost, IP Address=127.0.0.1, ..."
        $raw = $sanExt.Format($false)
        $entries = @()
        foreach ($part in ($raw -split ',')) {
            $p = $part.Trim()
            if ($p -match '^DNS Name=(.+)$')      { $entries += @{ Kind = 'Dns'; Value = $Matches[1].Trim() } }
            elseif ($p -match '^IP Address=(.+)$') { $entries += @{ Kind = 'Ip';  Value = $Matches[1].Trim() } }
        }
        return $entries
    }
    finally { $cert.Dispose() }
}

$certMissingSan = $false
if (Test-Path $PfxPath) {
    $existingSan = Get-CertSanEntries $CerPath
    $haveDns = @($existingSan | Where-Object Kind -eq 'Dns' | ForEach-Object Value)
    $haveIp  = @($existingSan | Where-Object Kind -eq 'Ip'  | ForEach-Object Value)

    $missing = @()
    foreach ($ip in $sanIps) {
        if ($haveIp -notcontains $ip) { $missing += "IP:$ip" }
    }
    foreach ($dns in $sanDnsList) {
        if ($haveDns -notcontains $dns) { $missing += "DNS:$dns" }
    }

    if ($missing.Count -gt 0) {
        if ($NewCert) {
            # Case B: explicit regeneration was requested - do NOT throw.
            # Proceed to the generation step below; the NEW certificate
            # is validated against the requested SANs right after it is
            # generated (never trusted blindly).
            Write-Host ''
            Write-Host "The EXISTING certificate does not cover the requested SAN entries:" -ForegroundColor Yellow
            Write-Host "  Missing: $($missing -join ', ')" -ForegroundColor Yellow
            Write-Host "  Existing SAN: $($existingSan | ForEach-Object { "$($_.Kind):$($_.Value)" })" -ForegroundColor Yellow
            Write-Host '-NewCert was supplied - regenerating the certificate below.' -ForegroundColor Green
            Write-Host 'NOTE: regenerating changes the certificate fingerprint - every' -ForegroundColor Yellow
            Write-Host 'client must be reconfigured with the NEW pin afterwards.' -ForegroundColor Yellow
        }
        else {
            # Case A: reject startup with clear regeneration instructions.
            Write-Host ''
            Write-Host "The EXISTING certificate does not cover the requested SAN entries:" -ForegroundColor Red
            Write-Host "  Missing: $($missing -join ', ')" -ForegroundColor Red
            Write-Host "  Existing SAN: $($existingSan | ForEach-Object { "$($_.Kind):$($_.Value)" })" -ForegroundColor Yellow
            Write-Host ''
            Write-Host 'Regeneration is REQUIRED and is never done silently.' -ForegroundColor Red
            Write-Host 'Run again with -NewCert to replace the certificate:' -ForegroundColor Yellow
            Write-Host "  .\run-server.ps1 -ServerIP $ServerIP -NewCert" -ForegroundColor Yellow
            Write-Host ''
            Write-Host 'NOTE: regenerating changes the certificate fingerprint - every' -ForegroundColor Yellow
            Write-Host 'client must be reconfigured with the NEW pin afterwards.' -ForegroundColor Yellow
            throw 'Certificate lacks the requested SAN entries. Re-run with -NewCert to regenerate explicitly.'
        }
    }
    else {
        Write-Host "Existing certificate covers all requested SAN entries." -ForegroundColor Green
    }
}
else {
    # Case D: no certificate yet.
    if (-not $NewCert) {
        throw "No certificate at $PfxPath. Run again with -NewCert to generate one explicitly."
    }
    Write-Host 'No certificate found - it will be generated (-NewCert supplied).' -ForegroundColor Yellow
}

if ($NewCert) {
    Write-Step 'Generating LAN-compatible certificate (explicit -NewCert)'

    if (Test-Path $PfxPath) {
        Write-Host 'Replacing the EXISTING certificate (explicit -NewCert request).' -ForegroundColor Yellow
        Write-Host 'All clients must be updated with the NEW pin afterwards.' -ForegroundColor Yellow
    }

    $env:CHATAPP_CERT_SAN_IPS = ($sanIps -join ',')
    $env:CHATAPP_CERT_SAN_DNS = ($sanDnsList -join ',')

    dotnet run --project src/PfxDiagnostic --no-build -- $CertDir | Tee-Object -Variable pfxOutput
    Remove-Item Env:CHATAPP_CERT_SAN_IPS -ErrorAction SilentlyContinue
    Remove-Item Env:CHATAPP_CERT_SAN_DNS -ErrorAction SilentlyContinue
    if ($LASTEXITCODE -ne 0) { throw 'Certificate generation FAILED.' }

    # Validate the NEW certificate before continuing: it must contain
    # every requested SAN entry (loopback entries are always preserved
    # by the generator). A failed regeneration never reaches startup.
    $newSan = Get-CertSanEntries $CerPath
    $newDns = @($newSan | Where-Object Kind -eq 'Dns' | ForEach-Object Value)
    $newIp  = @($newSan | Where-Object Kind -eq 'Ip'  | ForEach-Object Value)
    $stillMissing = @()
    foreach ($ip in $sanIps) {
        if ($newIp -notcontains $ip) { $stillMissing += "IP:$ip" }
    }
    foreach ($dns in $sanDnsList) {
        if ($newDns -notcontains $dns) { $stillMissing += "DNS:$dns" }
    }
    if ($stillMissing.Count -gt 0) {
        throw "Regenerated certificate still lacks requested SAN entries: $($stillMissing -join ', ')"
    }
    Write-Host 'Regenerated certificate covers all requested SAN entries:' -ForegroundColor Green
    Write-Host "  $($newSan | ForEach-Object { "$($_.Kind):$($_.Value)" })" -ForegroundColor Green

    $pfxPasswordLine = ($pfxOutput | Select-String -Pattern 'PFX password:\s*(.+)$')
    if ($pfxPasswordLine) {
        Set-Content -Path $PfxPasswordFile -Value $pfxPasswordLine.Matches[0].Groups[1].Value.Trim() -NoNewline
        Write-Host 'PFX password saved to certs/pfx-password.txt (git-ignored).' -ForegroundColor Green
    }
    else {
        throw 'Could not capture the PFX password. Set $env:CHATAPP_PFX_PASSWORD manually before starting the server.'
    }
}

# -----------------------------------------------------------------------------
# Step 8: Compute and display the public certificate SHA-256 pin
# -----------------------------------------------------------------------------
if (-not (Test-Path $CerPath)) {
    throw "No certificate at $CerPath. Run again with -NewCert to generate one."
}

Write-Step 'Computing TLS pin (SHA-256 of public certificate)'

$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($CerPath)
$sha256 = [System.Security.Cryptography.SHA256]::Create()
try {
    $hashBytes = $sha256.ComputeHash($cert.RawData)
}
finally {
    $sha256.Dispose()
}
$TlsPin = ($hashBytes | ForEach-Object { $_.ToString('x2') }) -join ''
$cert.Dispose()

Write-Host ''
Write-Host "TLS PIN (give this to every client):" -ForegroundColor Green
Write-Host "  $TlsPin" -ForegroundColor Green
Write-Host ''

# -----------------------------------------------------------------------------
# Resolve the PFX password (never printed)
# -----------------------------------------------------------------------------
if ($env:CHATAPP_PFX_PASSWORD) {
    $PfxPassword = $env:CHATAPP_PFX_PASSWORD
}
elseif (Test-Path $PfxPasswordFile) {
    $PfxPassword = (Get-Content $PfxPasswordFile -Raw).Trim()
}
else {
    Write-Host ''
    $PfxPassword = Read-Host "Enter the PFX password for $PfxPath"
}

# -----------------------------------------------------------------------------
# Step 9: Start ONLY the server
# -----------------------------------------------------------------------------
Write-Step 'Starting server (no WPF clients)'

$transferPortEnv = if ($TransferPort -gt 0) { $TransferPort } else { '' }

$serverCmd = @"
`$env:CHATAPP_DB='$(Resolve-DbConnectionString)'
`$env:CHATAPP_PFX_PATH='$PfxPath'
`$env:CHATAPP_PFX_PASSWORD='$PfxPassword'
`$env:CHATAPP_AVATAR_DIR='$StorageRoot\avatars'
`$env:CHATAPP_ATTACHMENT_DIR='$StorageRoot\attachments'
$(if ($transferPortEnv) { "`$env:CHATAPP_TRANSFER_PORT='$transferPortEnv'" })
Set-Location '$RepoRoot'
Write-Host '=== SecureChatApp SERVER (Ctrl+C to stop) ===' -ForegroundColor Yellow
dotnet run --project src/Chat.Server --no-build
"@

Start-Process powershell -ArgumentList '-NoExit', '-Command', $serverCmd

# Wait for the listener
Write-Host 'Waiting for the server to listen on port 5000...'
$deadline = (Get-Date).AddSeconds(60)
$serverUp = $false
while ((Get-Date) -lt $deadline) {
    try {
        $tcp = New-Object System.Net.Sockets.TcpClient
        $tcp.Connect('127.0.0.1', 5000)
        $tcp.Close()
        $serverUp = $true
        break
    }
    catch {
        Start-Sleep -Seconds 1
    }
}

# -----------------------------------------------------------------------------
# Step 10: Summary
# -----------------------------------------------------------------------------
$effectiveTransferPort = if ($transferPortEnv) { $transferPortEnv } else { 5001 }

Write-Host ''
if ($serverUp) {
    Write-Host 'Server is up.' -ForegroundColor Green
}
else {
    Write-Host 'Server did not open port 5000 within 60s - check the server window for errors.' -ForegroundColor Red
}

Write-Host ''
Write-Host '=============================================================' -ForegroundColor Cyan
Write-Host ' LAN SERVER RUNNING' -ForegroundColor Cyan
Write-Host '=============================================================' -ForegroundColor Cyan
Write-Host " Client host (CHATAPP_SERVER_HOST): $ServerIP"
Write-Host " Chat channel port:    5000 (TLS)"
Write-Host " Transfer channel port: $effectiveTransferPort (TLS)"
Write-Host " TLS pin: $TlsPin"
Write-Host ''
Write-Host ' On each client machine run:'
Write-Host "   .\run-client.ps1 -ServerHost $ServerIP -TlsPin $TlsPin"
Write-Host ''
Write-Host ' Firewall (run once as Administrator, restricted to your subnet):'
Write-Host "   New-NetFirewallRule -DisplayName 'SecureChatApp chat 5000' -Direction Inbound -Protocol TCP -LocalPort 5000 -Action Allow -Profile Private -RemoteAddress <your-subnet>"
Write-Host "   New-NetFirewallRule -DisplayName 'SecureChatApp files $effectiveTransferPort' -Direction Inbound -Protocol TCP -LocalPort $effectiveTransferPort -Action Allow -Profile Private -RemoteAddress <your-subnet>"
Write-Host '=============================================================' -ForegroundColor Cyan
