<#
.SYNOPSIS
  Updates the per-user Cua Driver installation that cua-kraft forwards to (passthrough), checked and reversible.

.DESCRIPTION
  Run elevated (for example over SSH as an administrator). For the given Windows account it
    1. finds the installation (%LOCALAPPDATA%\Programs\Cua\cua-driver\bin -> <profile>\.cua-driver\packages\current),
    2. downloads the release zip from GitHub (trycua/cua, tag cua-driver-rs-v<version>), checks it against the
       release's SHA256SUMS and requires a valid Authenticode signature of "Cua AI, Inc." on cua-driver.exe,
    3. unpacks it next to the installed releases and points the 'current' junction at it
       (the previous target is kept in packages\current.previous for -Rollback),
    4. turns telemetry off for that account (<profile>\.cua-driver\config.json: telemetry_enabled = false),
    5. stops the account's running 'cua-driver serve' and starts its autostart task again, if there is one.
  cua-kraft checks the upstream by file identity and signature (upstream_path), so the junction switch needs no
  kraft configuration change.

.PARAMETER User
  Windows account whose installation is updated (profile folder name under C:\Users).
.PARAMETER Version
  Release version such as 0.73.7, or 'latest' (newest cua-driver-rs release tag, nightlies excluded).
.PARAMETER Check
  Only report installed and target version and verify the download; change nothing.
.PARAMETER Rollback
  Point 'current' back at the release recorded in current.previous.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File update-cua-driver.ps1 -User alice -Check
  powershell -NoProfile -ExecutionPolicy Bypass -File update-cua-driver.ps1 -User alice -Version 0.73.7
  powershell -NoProfile -ExecutionPolicy Bypass -File update-cua-driver.ps1 -User alice -Rollback
#>
param(
    [Parameter(Mandatory = $true)][string]$User,
    [string]$Version = 'latest',
    [switch]$Check,
    [switch]$Rollback
)
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Say($m) { Write-Output ('update-cua-driver: ' + $m) }
function Fail($m) { Write-Output ('update-cua-driver: ERROR ' + $m); exit 1 }

if ($User -notmatch '^[A-Za-z0-9._-]{1,64}$') { Fail "invalid user name '$User'" }
$profileDir = (Get-CimInstance Win32_UserProfile | Where-Object { (Split-Path $_.LocalPath -Leaf) -ieq $User } | Select-Object -First 1).LocalPath
if (-not $profileDir) { Fail "no profile for user '$User'" }
$pkg = Join-Path $profileDir '.cua-driver\packages'
$releases = Join-Path $pkg 'releases'
$current = Join-Path $pkg 'current'
$prevFile = Join-Path $pkg 'current.previous'
$bin = Join-Path $profileDir 'AppData\Local\Programs\Cua\cua-driver\bin'
if (-not (Test-Path $current)) { Fail "no Cua Driver package installation found ($current); install it once with the official installer as that user" }

function Target($p) { $i = Get-Item $p -Force; if ($i.Attributes -band [IO.FileAttributes]::ReparsePoint) { return ($i.Target | Select-Object -First 1) } return $null }
function ExeVersion($dir) {
    $exe = Join-Path $dir 'cua-driver.exe'
    if (-not (Test-Path $exe)) { return $null }
    $env:DO_NOT_TRACK = '1'
    return ((& $exe --version 2>&1) -join ' ').Trim()
}
$installedDir = Target $current
Say ("installed: " + (ExeVersion $current) + " (" + $installedDir + ")")

function SwitchTo($dir) {
    $old = Target $current
    # remove only the junction itself, never its target
    cmd /c rmdir "$current" | Out-Null
    if (Test-Path $current) { Fail "could not remove junction $current" }
    New-Item -ItemType Junction -Path $current -Target $dir | Out-Null
    if ((Target $current) -ne $dir) { Fail "junction $current does not point at $dir" }
    if ($old) { Set-Content -Path $prevFile -Value $old -Encoding ASCII }
}

function Restart-Driver {
    $exeRoot = (Resolve-Path $releases).Path
    $procs = Get-CimInstance Win32_Process -Filter "Name='cua-driver.exe'" | Where-Object { $_.ExecutablePath -and ($_.ExecutablePath -like "$exeRoot*" -or $_.ExecutablePath -like "$bin*") }
    foreach ($p in $procs) { Say ("stopping cua-driver pid " + $p.ProcessId); Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
    $tasks = Get-ScheduledTask | Where-Object { ($_.Actions | ForEach-Object { $_.Execute + ' ' + $_.Arguments }) -match 'cua-driver' -and ($_.Actions | ForEach-Object { $_.Execute + ' ' + $_.Arguments }) -match 'serve' }
    foreach ($t in $tasks) { Say ("starting task " + $t.TaskName); Start-ScheduledTask -TaskPath $t.TaskPath -TaskName $t.TaskName -ErrorAction SilentlyContinue }
    if (-not $tasks) { Say "no autostart task found: cua-driver starts again with the next session or call" }
}

function Disable-Telemetry {
    $cfgDir = Join-Path $profileDir '.cua-driver'
    $cfg = Join-Path $cfgDir 'config.json'
    $obj = @{}
    if (Test-Path $cfg) {
        try { $j = Get-Content $cfg -Raw | ConvertFrom-Json; foreach ($p in $j.PSObject.Properties) { $obj[$p.Name] = $p.Value } } catch { Say "config.json unreadable, rewriting it with telemetry off only" }
    }
    $obj['telemetry_enabled'] = $false
    $text = ($obj | ConvertTo-Json -Depth 5)
    [IO.File]::WriteAllText($cfg, $text, (New-Object Text.UTF8Encoding($false)))
    Say "telemetry off ($cfg)"
}

if ($Rollback) {
    if (-not (Test-Path $prevFile)) { Fail "no current.previous: nothing to roll back to" }
    $prev = (Get-Content $prevFile -Raw).Trim()
    if (-not (Test-Path (Join-Path $prev 'cua-driver.exe'))) { Fail "previous release $prev is missing" }
    SwitchTo $prev
    Restart-Driver
    Say ("rolled back to " + (ExeVersion $current))
    exit 0
}

# ---- target version
if ($Version -eq 'latest') {
    $rel = Invoke-RestMethod -UseBasicParsing 'https://api.github.com/repos/trycua/cua/releases?per_page=60' -Headers @{ 'User-Agent' = 'cua-kraft-update' }
    $tag = ($rel | Where-Object { $_.tag_name -match '^cua-driver-rs-v\d+\.\d+\.\d+$' } | Select-Object -First 1).tag_name
    if (-not $tag) { Fail "no cua-driver-rs release tag found" }
    $Version = $tag -replace '^cua-driver-rs-v', ''
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { Fail "invalid version '$Version'" }
$dest = Join-Path $releases ("$Version-x86_64-pc-windows-msvc")
Say "target: $Version"
if ($installedDir -and ((Resolve-Path $installedDir).Path -eq $dest)) { Say "already installed"; if (-not $Check) { Disable-Telemetry }; exit 0 }

# ---- download and verify (into a staging folder next to the releases, never into the user's TEMP)
$stage = Join-Path $pkg ("stage-" + $Version)
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $base = "https://github.com/trycua/cua/releases/download/cua-driver-rs-v$Version"
    $zipName = "cua-driver-rs-$Version-windows-x86_64-binary.zip"
    $zip = Join-Path $stage $zipName
    Invoke-WebRequest -UseBasicParsing "$base/$zipName" -OutFile $zip
    Invoke-WebRequest -UseBasicParsing "$base/SHA256SUMS" -OutFile (Join-Path $stage 'SHA256SUMS')
    $want = ((Get-Content (Join-Path $stage 'SHA256SUMS')) | Where-Object { $_ -match ([regex]::Escape($zipName) + '$') } | Select-Object -First 1) -split '\s+' | Select-Object -First 1
    $have = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
    if (-not $want -or $have -ne $want.ToLower()) { Fail "SHA-256 mismatch for $zipName" }
    Say "sha256 ok"
    $x = Join-Path $stage 'x'
    Expand-Archive $zip -DestinationPath $x
    $exe = Get-ChildItem $x -Recurse -Filter cua-driver.exe | Select-Object -First 1
    if (-not $exe) { Fail "cua-driver.exe missing in $zipName" }
    $sig = Get-AuthenticodeSignature $exe.FullName
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'O="?Cua AI, Inc\.') { Fail ("signature not valid: " + $sig.Status + " " + $sig.SignerCertificate.Subject) }
    Say ("signature ok: " + $sig.SignerCertificate.Subject)
    $v = ExeVersion $exe.Directory.FullName
    if ($v -notmatch [regex]::Escape($Version)) { Fail "unpacked binary reports '$v'" }
    if ($Check) { Say "check only: $v verified, nothing changed"; exit 0 }
    if (Test-Path $dest) { Remove-Item -Recurse -Force $dest }
    Move-Item $exe.Directory.FullName $dest
    SwitchTo $dest
    Disable-Telemetry
    Restart-Driver
    Say ("updated: " + (ExeVersion $current) + "; roll back with -Rollback")
}
finally {
    if (Test-Path $stage) { Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue }
}
