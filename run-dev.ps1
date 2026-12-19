# =============================================================================
# SecureChatApp - One-shot dev run script
# =============================================================================
# Usage:
#   .\run-dev.ps1                 # full flow: build -> DB -> cert -> server -> 2 clients
#   .\run-dev.ps1 -SkipBuild      # skip the solution build
#   .\run-dev.ps1 -SkipDb         # skip migrations (DB already up to date)
#   .\run-dev.ps1 -SkipServer     # only build/DB/cert, do not start processes
#
# What it does:
#   1. Builds the solution
#   2. Ensures PostgreSQL is reachable and applies EF migrations (securechat_dev)
#   3. Generates the TLS dev certificate (certs/server.pfx) if missing
#   4. Computes the SHA-256 TLS pin from the certificate
#   5. Starts the server (ports 5000 chat TLS + 5001 file transfer)
#   6. Starts TWO WPF clients (user A and user B) with the pin set
#
# Prerequisites:
#   - .NET 8 SDK, dotnet-ef tool (script installs it if missing)
#   - PostgreSQL on localhost:5432 (user postgres). Adjust $DbPassword below.
# =============================================================================

param(
    [switch]$SkipBuild,
    [switch]$SkipDb,
    [switch]$SkipServer,
    [switch]$NewCert
)

$ErrorActionPreference = 'Stop'

# -----------------------------------------------------------------------------
# Configuration - adjust to your environment
# -----------------------------------------------------------------------------
$DbHost     = 'localhost'
$DbPort     = 5432
$DbName     = 'securechat_dev'
$DbUser     = 'postgres'
$DbPassword = 'nhom9@123_abc'   # <-- change if your postgres password differs

$RepoRoot   = $PSScriptRoot
$ConnString = "Host=$DbHost;Port=$DbPort;Database=$DbName;Username=$DbUser;Password=$DbPassword"

$CertDir        = Join-Path $RepoRoot 'certs'
$PfxPath        = Join-Path $CertDir 'server.pfx'
$CerPath        = Join-Path $CertDir 'server.cer'
$PfxPasswordFile = Join-Path $CertDir 'pfx-password.txt'
$StorageRoot    = Join-Path $RepoRoot 'server-storage'

Set-Location $RepoRoot

function Write-Step($message) {
    Write-Host ""
    Write-Host "==> $message" -ForegroundColor Cyan
}

# -----------------------------------------------------------------------------
# Step 1: Build
# -----------------------------------------------------------------------------
if (-not $SkipBuild) {
    Write-Step 'Building app projects (server + client, no test/diagnostic projects)'

    # Build ONLY the runnable app projects instead of the whole
    # solution: the solution also contains unit-test and manual-
    # diagnostic projects that are irrelevant for a dev run and can
    # break the build (e.g. nested diagnostic folders globbed by a
    # non-WPF csproj). The WPF client build also produces the exe
    # both clients run with --no-build below.
    dotnet build src/Chat.Server/Chat.Server.csproj -p:EnableWindowsTargeting=true --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Server build FAILED.' }

    dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Client build FAILED.' }

    dotnet build src/PfxDiagnostic/PfxDiagnostic.csproj -p:EnableWindowsTargeting=true --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'PfxDiagnostic build FAILED.' }

    Write-Host 'Build succeeded.' -ForegroundColor Green
}
else {
    Write-Step 'Skipping build (-SkipBuild)'
}

# -----------------------------------------------------------------------------
# Step 2: Database + migrations
# -----------------------------------------------------------------------------
if (-not $SkipDb) {
    Write-Step 'Checking PostgreSQL connectivity'

    $pgReady = $false
    try {
        $tcp = New-Object System.Net.Sockets.TcpClient
        $tcp.Connect($DbHost, $DbPort)
        $tcp.Close()
        $pgReady = $true
    }
    catch {
        Write-Host "PostgreSQL not reachable on ${DbHost}:${DbPort}." -ForegroundColor Yellow
    }

    if (-not $pgReady) {
        if (Get-Command docker -ErrorAction SilentlyContinue) {
            Write-Host 'Starting PostgreSQL via docker compose...'
            docker compose up -d
            if ($LASTEXITCODE -ne 0) { throw 'docker compose up failed.' }
            Start-Sleep -Seconds 5
        }
        else {
            throw "PostgreSQL is not running on ${DbHost}:${DbPort} and Docker is unavailable. Start PostgreSQL manually and re-run."
        }
    }
    else {
        Write-Host 'PostgreSQL is reachable.' -ForegroundColor Green
    }

    Write-Step "Applying EF migrations to $DbName"

    if (-not (Get-Command dotnet-ef -ErrorAction SilentlyContinue)) {
        Write-Host 'dotnet-ef not found - installing...'
        dotnet tool install --global dotnet-ef
        if ($LASTEXITCODE -ne 0) { throw 'dotnet-ef install failed.' }
        # Refresh PATH for the current session after a global tool install.
        $env:PATH = [System.Environment]::GetEnvironmentVariable('PATH', 'User')
    }

    $env:CHATAPP_DB = $ConnString
    dotnet ef database update `
        --project src/Chat.Server.Infrastructure `
        --startup-project src/Chat.Server.Infrastructure
    if ($LASTEXITCODE -ne 0) { throw 'EF migrations FAILED.' }
    Write-Host 'Database is up to date.' -ForegroundColor Green
}
else {
    Write-Step 'Skipping database step (-SkipDb)'
}

# -----------------------------------------------------------------------------
# Step 3: TLS dev certificate
# -----------------------------------------------------------------------------
Write-Step 'Ensuring TLS dev certificate'

if ((Test-Path $PfxPath) -and -not $NewCert) {
    Write-Host "Certificate already exists: $PfxPath" -ForegroundColor Green
}
else {
    if ($NewCert) {
        Write-Host '-NewCert: regenerating the certificate (old password forgotten).'
    }
    Write-Host 'Generating certificate via PfxDiagnostic...'
    # PfxDiagnostic prints the generated PFX password to stdout.
    dotnet run --project src/PfxDiagnostic --no-build | Tee-Object -Variable pfxOutput
    if ($LASTEXITCODE -ne 0) { throw 'Certificate generation FAILED.' }

    $pfxPasswordLine = ($pfxOutput | Select-String -Pattern 'PFX password:\s*(.+)$')
    if ($pfxPasswordLine) {
        $script:GeneratedPfxPassword = $pfxPasswordLine.Matches[0].Groups[1].Value.Trim()
        Write-Host "Captured PFX password from generator output." -ForegroundColor Green

        # Persist the password next to the certificate so later runs
        # can load it automatically. certs/ is git-ignored.
        Set-Content -Path $PfxPasswordFile -Value $script:GeneratedPfxPassword -NoNewline
        Write-Host "PFX password saved to: $PfxPasswordFile" -ForegroundColor Green
    }
    else {
        throw 'Could not capture the PFX password from PfxDiagnostic output. Read it from the console above and set $env:CHATAPP_PFX_PASSWORD manually.'
    }
}

# -----------------------------------------------------------------------------
# Step 4: TLS pin (SHA-256 of the certificate)
# -----------------------------------------------------------------------------
Write-Step 'Computing TLS pin (SHA-256 of cert)'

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

Write-Host "TLS pin: $TlsPin" -ForegroundColor Green

# -----------------------------------------------------------------------------
# Resolve the PFX password (existing cert or freshly generated)
# -----------------------------------------------------------------------------
# Priority: freshly generated > CHATAPP_PFX_PASSWORD env > saved file > prompt.
if ($script:GeneratedPfxPassword) {
    $PfxPassword = $script:GeneratedPfxPassword
}
elseif ($env:CHATAPP_PFX_PASSWORD) {
    $PfxPassword = $env:CHATAPP_PFX_PASSWORD
}
elseif (Test-Path $PfxPasswordFile) {
    $PfxPassword = (Get-Content $PfxPasswordFile -Raw).Trim()
    Write-Host "PFX password loaded from: $PfxPasswordFile" -ForegroundColor Green
}
else {
    Write-Host ''
    $PfxPassword = Read-Host "Enter the PFX password for $PfxPath"
}

if ($SkipServer) {
    Write-Step 'Skipping server/client startup (-SkipServer). Setup complete.'
    Write-Host "To start manually:"
    Write-Host "  `$env:CHATAPP_DB='$ConnString'"
    Write-Host "  `$env:CHATAPP_PFX_PATH='$PfxPath'"
    Write-Host "  `$env:CHATAPP_PFX_PASSWORD='<pfx-password>'"
    Write-Host "  dotnet run --project src/Chat.Server"
    return
}

# -----------------------------------------------------------------------------
# Step 5: Start the server in a new window
# -----------------------------------------------------------------------------
Write-Step 'Starting server (ports 5000 + 5001) in a new window'

$serverCmd = @"
`$env:CHATAPP_DB='$ConnString'
`$env:CHATAPP_PFX_PATH='$PfxPath'
`$env:CHATAPP_PFX_PASSWORD='$PfxPassword'
`$env:CHATAPP_AVATAR_DIR='$StorageRoot\avatars'
`$env:CHATAPP_ATTACHMENT_DIR='$StorageRoot\attachments'
Set-Location '$RepoRoot'
Write-Host '=== SecureChatApp SERVER (Ctrl+C to stop) ===' -ForegroundColor Yellow
dotnet run --project src/Chat.Server --no-build
"@

Start-Process powershell -ArgumentList '-NoExit', '-Command', $serverCmd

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

if ($serverUp) {
    Write-Host 'Server is up on port 5000.' -ForegroundColor Green
}
else {
    Write-Host 'Server did not open port 5000 within 60s - check the server window for errors.' -ForegroundColor Red
}

# -----------------------------------------------------------------------------
# Step 6: Start two WPF clients in new windows
# -----------------------------------------------------------------------------
Write-Step 'Starting two WPF clients (user A and user B) in new windows'

$clientCmd = @"
`$env:CHATAPP_TLS_PIN_SHA256='$TlsPin'
Set-Location '$RepoRoot'
Write-Host '=== SecureChatApp CLIENT (close the window to exit) ===' -ForegroundColor Yellow
dotnet run --project src/Chat.Client.Wpf --no-build
"@

Start-Process powershell -ArgumentList '-NoExit', '-Command', $clientCmd
Start-Sleep -Seconds 2
Start-Process powershell -ArgumentList '-NoExit', '-Command', $clientCmd

# -----------------------------------------------------------------------------
# Done
# -----------------------------------------------------------------------------
Write-Host ''
Write-Host '=============================================================' -ForegroundColor Cyan
Write-Host ' All processes launched in separate windows:' -ForegroundColor Cyan
Write-Host '   - 1 server window (ports 5000 chat + 5001 transfer)'
Write-Host '   - 2 client windows (register two accounts and chat)'
Write-Host ''
Write-Host ' Quick test flow:'
Write-Host '   1. Register usera / userb in the two client windows'
Write-Host '   2. A searches B and sends a private message (live push)'
Write-Host '   3. Unread badge on the conversation list; opens -> resets'
Write-Host '   4. Attachment lines show a paperclip; double-click to download'
Write-Host '   5. A creates a group, invites B, B accepts, A approves'
Write-Host '   6. B blocks A -> A gets "blocked" on the next send'
Write-Host '=============================================================' -ForegroundColor Cyan
