# =============================================================================
# SecureChatApp - LAN client startup script
# =============================================================================
# Usage:
#   .\run-client.ps1 -ServerHost 192.168.1.50 -TlsPin <sha256-pin>
#   .\run-client.ps1 -ServerHost 192.168.1.50 -TlsPin <sha256-pin> -ClientExe 'C:\deploy\client\Chat.Client.Wpf.exe'
#   .\run-client.ps1                            # local mode: loopback + pin from certs/server.cer
#
# What it does:
#   1. Validates -ServerHost (IP or DNS name)
#   2. Validates -TlsPin (64 hex characters)
#   3. Sets CHATAPP_SERVER_HOST and CHATAPP_TLS_PIN_SHA256
#   4. Starts the WPF client with the configured environment
#
# This script NEVER:
#   - starts a server
#   - connects to PostgreSQL
#   - applies database migrations
#   - requires the server PFX file, private key, or PFX password
#
# (Replaces the earlier local-only "extra client window" script; the
# local workflow is preserved via parameterless invocation.)
# =============================================================================
param(
    # Hostname or IPv4 address of the machine running the chat server.
    # Optional: defaults to 127.0.0.1 (local workflow, unchanged).
    [string]$ServerHost = '',

    # SHA-256 fingerprint of the server's public certificate
    # (64 hex characters; printed by run-server.ps1 on the server).
    # Optional in local mode: computed from certs/server.cer.
    [string]$TlsPin = '',

    # Optional path to a published client executable. When omitted,
    # the script runs the client from the repository via dotnet run.
    [string]$ClientExe = ''
)

$ErrorActionPreference = 'Stop'

$RepoRoot = $PSScriptRoot
$CertDir  = Join-Path $RepoRoot 'certs'
$CerPath  = Join-Path $CertDir 'server.cer'

Set-Location $RepoRoot

# -----------------------------------------------------------------------------
# Resolve ServerHost: explicit -ServerHost, otherwise loopback default
# -----------------------------------------------------------------------------
$ServerHost = $ServerHost.Trim()
if (-not $ServerHost) {
    $ServerHost = '127.0.0.1'
    Write-Host 'ServerHost not set - defaulting to 127.0.0.1 (local workflow).' -ForegroundColor Yellow
}

$parsedIp = $null
if ([System.Net.IPAddress]::TryParse($ServerHost, [ref]$parsedIp)) {
    if ($parsedIp.Equals([System.Net.IPAddress]::Loopback) -or
        $parsedIp.Equals([System.Net.IPAddress]::IPv6Loopback)) {
        Write-Host 'NOTE: loopback target - use run-dev.ps1 for the full local workflow.' -ForegroundColor Yellow
    }
}
elseif ($ServerHost -notmatch '^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*$') {
    throw "ServerHost '$ServerHost' is neither a valid IP address nor a valid DNS name."
}

# -----------------------------------------------------------------------------
# Resolve TlsPin: explicit -TlsPin, otherwise compute from certs/server.cer
# -----------------------------------------------------------------------------
$TlsPin = ($TlsPin -replace '[:\s]', '').Trim('"', "'").ToLowerInvariant()

if (-not $TlsPin) {
    if (-not (Test-Path $CerPath)) {
        throw "TLS pin not provided and no certificate at '$CerPath'. Pass -TlsPin (printed by run-server.ps1 on the server machine)."
    }

    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($CerPath)
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $TlsPin = ([System.BitConverter]::ToString($sha256.ComputeHash($cert.RawData)) -replace '-', '').ToLowerInvariant()
    }
    finally {
        $sha256.Dispose()
        $cert.Dispose()
    }
}

if ($TlsPin -notmatch '^[0-9a-f]{64}$') {
    throw "TlsPin must be a SHA-256 fingerprint (64 hex characters). Got: '$TlsPin'."
}

# -----------------------------------------------------------------------------
# Configure environment
# -----------------------------------------------------------------------------
$env:CHATAPP_SERVER_HOST    = $ServerHost
$env:CHATAPP_TLS_PIN_SHA256 = $TlsPin

Write-Host ''
Write-Host '=== SecureChatApp CLIENT ===' -ForegroundColor Yellow
Write-Host "Server host: $ServerHost (port 5000, TLS)"
Write-Host "TLS pin:     $($TlsPin.Substring(0, 12))..."
Write-Host ''

# -----------------------------------------------------------------------------
# Start the client
# -----------------------------------------------------------------------------
if ($ClientExe) {
    if (-not (Test-Path $ClientExe)) {
        throw "Client executable not found: $ClientExe"
    }
    Write-Host "Starting published client: $ClientExe"
    Start-Process -FilePath $ClientExe
}
else {
    $clientProject = Join-Path $RepoRoot 'src/Chat.Client.Wpf/Chat.Client.Wpf.csproj'
    $clientExe = Join-Path $RepoRoot 'src/Chat.Client.Wpf/bin/Debug/net8.0-windows/Chat.Client.Wpf.exe'

    if (-not (Test-Path $clientProject)) {
        throw "Client project not found: $clientProject. Copy the repository (or use -ClientExe with a published package)."
    }

    if (-not (Test-Path $clientExe)) {
        Write-Host 'Client binaries not found - building once...' -ForegroundColor Yellow
        dotnet build $clientProject -p:EnableWindowsTargeting=true --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw 'Client build FAILED.' }
    }

    Write-Host 'Starting client from repository...'
    dotnet run --project $clientProject --no-build
}
