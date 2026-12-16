# =============================================================================
# SecureChatApp - Launch one additional WPF client
# =============================================================================
# Usage:
#   .\run-client.ps1              # start one more client window (TLS pin auto-detected)
#   .\run-client.ps1 -Pin <sha>   # use an explicit TLS pin
#
# Prerequisites:
#   - The solution has been built (run-dev.ps1 or dotnet build).
#   - The server is already running on port 5000 (run-dev.ps1 starts it).
#
# The TLS pin is read from certs/server.cer (same source as run-dev.ps1),
# so the client connects to the dev server without certificate errors.
# =============================================================================

param(
    [string]$Pin = ''
)

$ErrorActionPreference = 'Stop'

$RepoRoot = $PSScriptRoot
$CertDir  = Join-Path $RepoRoot 'certs'
$CerPath  = Join-Path $CertDir 'server.cer'

Set-Location $RepoRoot

# -----------------------------------------------------------------------------
# Resolve the TLS pin: explicit -Pin, otherwise compute from certs/server.cer
# -----------------------------------------------------------------------------
if (-not $Pin) {
    if (-not (Test-Path $CerPath)) {
        throw "TLS certificate not found at '$CerPath'. Run .\run-dev.ps1 first (it generates the cert and the pin)."
    }

    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($CerPath)
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha256.ComputeHash($cert.RawData)
        $Pin = ([System.BitConverter]::ToString($hash) -replace '-', '').ToLowerInvariant()
    }
    finally {
        $sha256.Dispose()
    }
}

Write-Host "TLS pin: $Pin" -ForegroundColor Cyan

# -----------------------------------------------------------------------------
# Start one client in a new window
# -----------------------------------------------------------------------------
$clientCmd = @"
`$env:CHATAPP_TLS_PIN_SHA256='$Pin'
Set-Location '$RepoRoot'
Write-Host '=== SecureChatApp CLIENT (close the window to exit) ===' -ForegroundColor Yellow
dotnet run --project src/Chat.Client.Wpf --no-build
"@

Start-Process powershell -ArgumentList '-NoExit', '-Command', $clientCmd

Write-Host 'Client window launched.' -ForegroundColor Green
