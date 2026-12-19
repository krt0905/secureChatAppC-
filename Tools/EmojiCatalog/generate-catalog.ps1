# Generates the packaged emoji catalog for M7-01 "full Twemoji catalog".
#
# Inputs (downloaded, see report):
#   $env:TEMP\twemoji17\twemoji-17.0.3\assets\72x72\*.png   (Twemoji v17.0.3)
#   $env:TEMP\twemoji17\emoji-test.txt                       (CLDR/UTS#51 16.0
#                                                             emoji-test.txt;
#                                                             17.0 not published)
#   $env:TEMP\twemoji17\UnicodeData.txt                      (character names)
#
# Outputs (written into the repo):
#   src/Chat.Protocol/EmojiCatalogData.cs   — generated static catalog
#   src/Chat.Client.Wpf/Assets/Emoji/Catalog/*.png — 3,781 color PNGs
#
# The catalog contains every fully-qualified RGI emoji from emoji-test.txt that
# resolves to a Twemoji asset (all 3,781 do). Asset file names use Twemoji's
# naming: FE0F stripped, leading zeros trimmed, lower-case hex joined by '-'.
# For entries whose raw sequence contains FE0F *inside* a ZWJ sequence, the
# canonical ID keeps FE0F (the emoji-test.txt fully-qualified form) — the server
# stores exactly these canonical IDs and the client maps ID -> asset name.

param(
    [string]$TwemojiDir = "$env:TEMP\twemoji17\twemoji-17.0.3\assets\72x72",
    [string]$EmojiTestPath = "$env:TEMP\twemoji17\emoji-test.txt",
    [string]$UnicodeDataPath = "$env:TEMP\twemoji17\UnicodeData.txt",
    [string]$RepoRoot = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
)

$ErrorActionPreference = 'Stop'

$assetsOut = Join-Path $RepoRoot 'src\Chat.Client.Wpf\Assets\Emoji\Catalog'
$protocolOut = Join-Path $RepoRoot 'src\Chat.Protocol\EmojiCatalogData.cs'

# ---------------------------------------------------------------- helpers

# Twemoji asset naming: strip FE0F, trim leading zeros, lowercase, '-' joined.
# NOTE: Twemoji keeps FE0F inside ZWJ sequences when the upstream asset was
# generated from the qualified form (e.g. 1f636-200d-1f32b-fe0f.png), so we
# try both the stripped and the unstripped name when resolving.
function Get-AssetName([string[]]$codepoints) {
    ($codepoints |
        Where-Object { $_ -ne 'fe0f' } |
        ForEach-Object { $_.TrimStart('0') }) -join '-'
}

function Get-AssetNameQualified([string[]]$codepoints) {
    ($codepoints | ForEach-Object { $_.TrimStart('0') }) -join '-'
}

# Canonical reaction ID: the emoji CHARACTER sequence itself (e.g. "👍",
# "❤️", "🇨🇳"). This is what the six legacy reactions already store in
# message_reactions.emoji (varchar(32)) — keeping character form means
# existing rows stay valid with NO schema migration. FE0F is kept where
# the fully-qualified sequence contains it (e.g. ❤️ = 2764 FE0F).
function Get-CanonicalId([string[]]$codepoints) {
    ConvertFrom-Codepoints $codepoints
}

function ConvertFrom-Codepoints([string[]]$hexList) {
    -join ($hexList | ForEach-Object {
        [char]::ConvertFromUtf32([Convert]::ToInt32($_, 16))
    })
}

# ---------------------------------------------------------------- parse inputs

$pngNames = @{}
Get-ChildItem $TwemojiDir -Filter *.png | ForEach-Object {
    $pngNames[$_.BaseName] = $_.Length
}
Write-Host "Twemoji PNGs: $($pngNames.Count)"

# UnicodeData.txt: codepoint -> English name (for search keywords).
$cpNames = @{}
foreach ($line in [System.IO.File]::ReadLines($UnicodeDataPath)) {
    $parts = $line -split ';'
    if ($parts.Count -ge 2) {
        $cp = $parts[0].Trim().ToLower()
        if (-not $cpNames.ContainsKey($cp)) {
            $cpNames[$cp] = $parts[1].Trim()
        }
    }
}
Write-Host "UnicodeData names: $($cpNames.Count)"

# emoji-test.txt: walk groups/subgroups, collect fully-qualified entries.
$entries = New-Object System.Collections.Generic.List[object]
$group = ''
$subgroup = ''
foreach ($line in [System.IO.File]::ReadLines($EmojiTestPath)) {
    if ($line -match '^# group: (.+)$') { $group = $Matches[1].Trim(); continue }
    if ($line -match '^# subgroup: (.+)$') { $subgroup = $Matches[1].Trim(); continue }
    if ($line -notmatch '; fully-qualified') { continue }

    $cpPart = ($line -split ';')[0].Trim()
    $hexList = $cpPart.ToLower() -split '\s+'
    if ($hexList.Count -eq 0) { continue }

    $comment = ($line -split '#', 2)[1]
    # Comment format: "<emoji> E<version> <CLDR name>" — CLDR name may contain ':'
    # The emoji glyph itself is a surrogate pair; \S+ matches it. Strip it.
    $cldrName = ''
    $emojiVersion = ''
    if ($comment -match '^\S+\s+E([\d.]+)\s+(.+)$') {
        $emojiVersion = $Matches[1]
        $cldrName = $Matches[2].Trim()
    }
    if (-not $cldrName) { $cldrName = $comment.Trim() }
    # Remove any residual emoji glyph / version prefix from the name.
    $cldrName = $cldrName -replace '^[^\x00-\x7F]+\s*', ''
    $cldrName = $cldrName -replace '^E[\d.]+\s+', ''

    $assetName = Get-AssetName $hexList
    $assetNameQualified = Get-AssetNameQualified $hexList

    $entries.Add([pscustomobject]@{
        Codepoints         = $hexList
        CanonicalId        = (Get-CanonicalId $hexList)
        AssetName          = $assetName
        AssetNameQualified = $assetNameQualified
        Unicode            = ConvertFrom-Codepoints $hexList
        Name               = $cldrName
        EmojiVersion       = $emojiVersion
        Group              = $group
        Subgroup           = $subgroup
    })
}
Write-Host "Fully-qualified entries: $($entries.Count)"

# ---------------------------------------------------------------- resolve

$catalog = New-Object System.Collections.Generic.List[object]
$skipped = 0
foreach ($e in $entries) {
    $asset = $null
    if ($pngNames.ContainsKey($e.AssetName)) {
        $asset = $e.AssetName
    } elseif ($pngNames.ContainsKey($e.AssetNameQualified)) {
        $asset = $e.AssetNameQualified
    }
    if ($null -eq $asset) { $skipped++; continue }
    $catalog.Add([pscustomobject]@{
        Codepoints   = $e.Codepoints
        CanonicalId  = $e.CanonicalId
        AssetName    = $asset
        Unicode      = $e.Unicode
        Name         = $e.Name
        EmojiVersion = $e.EmojiVersion
        Group        = $e.Group
        Subgroup     = $e.Subgroup
    })
}
Write-Host "Catalog entries with assets: $($catalog.Count) (skipped $skipped)"

# ---------------------------------------------------------------- copy assets

New-Item -ItemType Directory -Force -Path $assetsOut | Out-Null
Get-ChildItem $assetsOut -Filter *.png | Remove-Item -Force
$totalBytes = 0L
foreach ($e in $catalog) {
    $src = Join-Path $TwemojiDir ($e.AssetName + '.png')
    $dst = Join-Path $assetsOut ($e.AssetName + '.png')
    Copy-Item $src $dst
    $totalBytes += (Get-Item $dst).Length
}
$pngCount = (Get-ChildItem $assetsOut -Filter *.png).Count
Write-Host "Copied $pngCount PNGs, $([Math]::Round($totalBytes/1MB,2)) MB"

# ---------------------------------------------------------------- build C# data

# Group order as in emoji-test.txt (CLDR order); dedupe subgroups.
$groupOrder = @($catalog | Group-Object Group | ForEach-Object { $_.Name })

# Search keywords: CLDR name + per-codepoint Unicode names (lowercased).
function Get-Keywords([object]$e, [hashtable]$cpNames) {
    $words = New-Object System.Collections.Generic.List[string]
    foreach ($w in ($e.Name -split '[\s\-\(\)\.,:&]+')) {
        if ($w) { $words.Add($w.ToLowerInvariant()) }
    }
    foreach ($cp in $e.Codepoints) {
        if ($cpNames.ContainsKey($cp)) {
            foreach ($w in ($cpNames[$cp] -split '[\s\-]+')) {
                if ($w -and $w -notin @('and','with','the')) {
                    $words.Add($w.ToLowerInvariant())
                }
            }
        }
    }
    ($words | Select-Object -Unique) -join ' '
}

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('// <auto-generated>')
[void]$sb.AppendLine('// Generated by Tools/EmojiCatalog/generate-catalog.ps1 — do not edit by hand.')
[void]$sb.AppendLine('//')
[void]$sb.AppendLine('// Source catalog: Unicode CLDR/UTS #51 emoji-test.txt v16.0 (RGI set).')
[void]$sb.AppendLine('// Assets: Twemoji v17.0.3 (jdecked fork), CC-BY 4.0, unmodified 72x72 PNGs.')
[void]$sb.AppendLine('// Every entry resolves to a packaged asset; asset file names follow')
[void]$sb.AppendLine('// Twemoji naming (FE0F stripped, leading zeros trimmed, lowercase hex).')
[void]$sb.AppendLine('// The canonical ReactionId stored in the DB and sent over the wire is the')
[void]$sb.AppendLine('// emoji CHARACTER sequence itself (UTF-16, max 32 units — matches the')
[void]$sb.AppendLine('// existing message_reactions.emoji varchar(32) column, no migration).')
[void]$sb.AppendLine('// </auto-generated>')
[void]$sb.AppendLine('#nullable enable')
[void]$sb.AppendLine()
[void]$sb.AppendLine('namespace Chat.Protocol;')
[void]$sb.AppendLine()
[void]$sb.AppendLine('/// <summary>')
[void]$sb.AppendLine('/// The packaged emoji catalog (M7-01): every RGI emoji supported by the')
[void]$sb.AppendLine('/// pinned Twemoji release. The server validates reaction codes against')
[void]$sb.AppendLine('/// this list; the client builds the picker, categories and search from it.')
[void]$sb.AppendLine('/// Static data — no runtime CDN requests, no reflection-heavy loading.')
[void]$sb.AppendLine('/// </summary>')
[void]$sb.AppendLine('public static class EmojiCatalog')
[void]$sb.AppendLine('{')
[void]$sb.AppendLine('    /// <summary>Catalog data version (CLDR/UTS#51 source version).</summary>')
[void]$sb.AppendLine('    public const string CatalogVersion = "16.0";')
[void]$sb.AppendLine()
[void]$sb.AppendLine('    /// <summary>Twemoji asset release the packaged PNGs come from.</summary>')
[void]$sb.AppendLine('    public const string TwemojiVersion = "17.0.3";')
[void]$sb.AppendLine()
[void]$sb.AppendLine('    /// <summary>One catalog entry: canonical id, asset name, metadata.</summary>')
[void]$sb.AppendLine('    public sealed record EmojiEntry(')
[void]$sb.AppendLine('        string ReactionId,')
[void]$sb.AppendLine('        string AssetName,')
[void]$sb.AppendLine('        string Name,')
[void]$sb.AppendLine('        string Group,')
[void]$sb.AppendLine('        string Subgroup,')
[void]$sb.AppendLine('        string Keywords)')
[void]$sb.AppendLine('    {')
[void]$sb.AppendLine('        /// <summary>pack:// URI of the color PNG for this entry.')
[void]$sb.AppendLine('        /// Assets are embedded in Chat.Client.Wpf (the only WPF')
[void]$sb.AppendLine('        /// assembly); the catalog itself lives in Chat.Protocol.')
[void]$sb.AppendLine('        /// </summary>')
[void]$sb.AppendLine('        public string PackUri =>')
[void]$sb.AppendLine('            "pack://application:,,,/Chat.Client.Wpf;component/Assets/Emoji/Catalog/"')
[void]$sb.AppendLine('            + AssetName + ".png";')
[void]$sb.AppendLine('    }')
[void]$sb.AppendLine()
[void]$sb.AppendLine('    /// <summary>All supported reactions, CLDR order, grouped by category.</summary>')
[void]$sb.AppendLine('    public static readonly IReadOnlyList<EmojiEntry> Entries = new EmojiEntry[]')
[void]$sb.AppendLine('    {')

foreach ($g in $groupOrder) {
    [void]$sb.AppendLine('        // ---- ' + $g)
    foreach ($e in ($catalog | Where-Object Group -eq $g)) {
        $kw = Get-Keywords $e $cpNames
        $esc = { param($s) $s -replace '\\', '\\' -replace '"', '\"' }
        [void]$sb.AppendLine(('        new("{0}", "{1}", "{2}", "{3}", "{4}", "{5}"),' -f `
            ($e.CanonicalId -replace '"', '\"'),
            ($e.AssetName -replace '"', '\"'),
            ($e.Name -replace '"', '\"'),
            ($g -replace '"', '\"'),
            ($e.Subgroup -replace '"', '\"'),
            ($kw -replace '"', '\"')))
    }
}

[void]$sb.AppendLine('    };')
[void]$sb.AppendLine()
[void]$sb.AppendLine('    /// <summary>Category names in display order.</summary>')
[void]$sb.AppendLine('    public static readonly IReadOnlyList<string> Groups = new[]')
[void]$sb.AppendLine('    {')
foreach ($g in $groupOrder) {
    [void]$sb.AppendLine(('        "{0}",' -f ($g -replace '"', '\"')))
}
[void]$sb.AppendLine('    };')
[void]$sb.AppendLine()
[void]$sb.AppendLine('    /// <summary>Lookup by canonical reaction id (exact match).</summary>')
[void]$sb.AppendLine('    public static readonly IReadOnlyDictionary<string, EmojiEntry> ById =')
[void]$sb.AppendLine('        Entries.ToDictionary(e => e.ReactionId, e => e, StringComparer.Ordinal);')
[void]$sb.AppendLine()
[void]$sb.AppendLine('    /// <summary>True when <paramref name="reactionId"/> is a supported')
[void]$sb.AppendLine('    /// catalog reaction (exact, case-sensitive).</summary>')
[void]$sb.AppendLine('    public static bool IsSupported(string? reactionId) =>')
[void]$sb.AppendLine('        reactionId is not null && ById.ContainsKey(reactionId);')
[void]$sb.AppendLine('}')

[System.IO.File]::WriteAllText($protocolOut, $sb.ToString(), (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Wrote $protocolOut ($((Get-Item $protocolOut).Length) bytes)"

# ---------------------------------------------------------------- summary

$sizeMb = [Math]::Round($totalBytes / 1MB, 2)
Write-Host ""
Write-Host "=== CATALOG SUMMARY ==="
Write-Host "entries: $($catalog.Count)"
Write-Host "groups: $($groupOrder.Count) - $($groupOrder -join ' | ')"
Write-Host "assets: $pngCount PNGs, $sizeMb MB"
Write-Host 'catalog version: 16.0 (CLDR/UTS#51), assets: Twemoji 17.0.3'
