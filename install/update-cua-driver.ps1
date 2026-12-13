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
  The user's folders are writable by that user, the script runs elevated: it refuses junctions/symbolic links in
  .cua-driver, packages, releases and config.json, downloads and verifies in a fresh admin-only folder under
  ProgramData (removed on exit), deletes with rmdir (does not follow junctions) and only runs signature-checked copies
  of cua-driver.exe from that folder (to read the version).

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
$work = $null
function Quit($code) { if ($work -and (Test-Path -LiteralPath $work)) { cmd /c rmdir /s /q "$work" | Out-Null }; exit $code }
function Fail($m) { Write-Output ('update-cua-driver: ERROR ' + $m); Quit 1 }
trap { Write-Output ('update-cua-driver: ERROR ' + $_); Quit 1 }   # terminating errors (download, paths) clean up too

if ($User -notmatch '^[A-Za-z0-9._-]{1,64}$') { Fail "invalid user name '$User'" }
$profileDir = (Get-CimInstance Win32_UserProfile | Where-Object { (Split-Path $_.LocalPath -Leaf) -ieq $User } | Select-Object -First 1).LocalPath
if (-not $profileDir) { Fail "no profile for user '$User'" }
$pkg = Join-Path $profileDir '.cua-driver\packages'
$releases = Join-Path $pkg 'releases'
$current = Join-Path $pkg 'current'
$prevFile = Join-Path $pkg 'current.previous'
$bin = Join-Path $profileDir 'AppData\Local\Programs\Cua\cua-driver\bin'
if (-not (Test-Path $current)) { Fail "no Cua Driver package installation found ($current); install it once with the official installer as that user" }

# The profile folders belong to the (non-admin) user, this script runs elevated: never run, delete through or write
# through anything the user could have swapped. Folders the user owns must be plain folders (no junction/symlink),
# executables run only as a signature-checked copy in an admin-only folder.
function IsLink($p) { (Test-Path -LiteralPath $p) -and ((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) }
function AssertPlain($p) { if (IsLink $p) { Fail "$p is a junction or symbolic link: refusing to work through it" } }
# checked at the start and again right before every write (the user could swap a folder during the download)
function AssertTree { foreach ($d in @((Join-Path $profileDir '.cua-driver'), $pkg, $releases)) { AssertPlain $d } }
AssertTree
function Target($p) { $i = Get-Item -LiteralPath $p -Force; if ($i.Attributes -band [IO.FileAttributes]::ReparsePoint) { return ($i.Target | Select-Object -First 1) } return $null }
function RemoveTree($p) { if (Test-Path -LiteralPath $p) { AssertPlain $p; cmd /c rmdir /s /q "$p" | Out-Null } }   # rmdir /s does not follow junctions inside

# admin-only work folder for this run (SYSTEM and Administrators, no inherited rights). A fresh random name, so a
# user cannot prepare it in advance; removed again on every exit (Quit).
$work = Join-Path $env:ProgramData ('cua-kraft-update-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true, $false)
foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($sid)), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
}
Set-Acl -LiteralPath $work -AclObject $acl

function SignatureOk($file) {
    $sig = Get-AuthenticodeSignature -LiteralPath $file
    return ($sig.Status -eq 'Valid' -and $sig.SignerCertificate.Subject -match 'O="?Cua AI, Inc\.')
}
# Version of a cua-driver.exe (the binary has no version resource): run a signature-checked copy from $work.
function ExeVersion($dir) {
    $exe = Join-Path $dir 'cua-driver.exe'
    if (-not (Test-Path -LiteralPath $exe)) { return $null }
    $tmp = Join-Path $work ('ver-' + [guid]::NewGuid().ToString('N') + '.exe')
    try {
        Copy-Item -LiteralPath $exe -Destination $tmp
        if (-not (SignatureOk $tmp)) { return "unknown (no valid Cua signature, not run)" }
        $env:DO_NOT_TRACK = '1'
        return ((& $tmp --version 2>&1) -join ' ').Trim()
    }
    finally { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
}
$installedDir = Target $current
Say ("installed: " + (ExeVersion $current) + " (" + $installedDir + ")")

function SwitchTo($dir) {
    AssertTree
    $old = Target $current
    # remove only the junction itself, never its target
    cmd /c rmdir "$current" | Out-Null
    if (Test-Path $current) { Fail "could not remove junction $current" }
    try { New-Item -ItemType Junction -Path $current -Target $dir | Out-Null }
    catch {
        if ($old) { New-Item -ItemType Junction -Path $current -Target $old -ErrorAction SilentlyContinue | Out-Null }
        Fail ("could not create junction $current -> $dir (" + $_.Exception.Message + "); restored the old target")
    }
    if ((Target $current) -ne $dir) { Fail "junction $current does not point at $dir" }
    if ($old) {
        if (Test-Path -LiteralPath $prevFile) { AssertPlain $prevFile; Remove-Item -LiteralPath $prevFile -Force }
        [IO.File]::WriteAllText($prevFile, $old, (New-Object Text.ASCIIEncoding))
    }
}

function Restart-Driver {
    $exeRoot = (Resolve-Path $releases).Path
    $procs = Get-CimInstance Win32_Process -Filter "Name='cua-driver.exe'" | Where-Object { $_.ExecutablePath -and ($_.ExecutablePath -like "$exeRoot*" -or $_.ExecutablePath -like "$bin*") }
    foreach ($p in $procs) { Say ("stopping cua-driver pid " + $p.ProcessId); Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
    $mine = '(^|\\)' + [regex]::Escape($User) + '$'   # only this account's tasks
    $tasks = Get-ScheduledTask | Where-Object { $_.Principal.UserId -match $mine -and ($_.Actions | ForEach-Object { $_.Execute + ' ' + $_.Arguments }) -match 'cua-driver' -and ($_.Actions | ForEach-Object { $_.Execute + ' ' + $_.Arguments }) -match 'serve' }
    foreach ($t in $tasks) { Say ("starting task " + $t.TaskName); Start-ScheduledTask -TaskPath $t.TaskPath -TaskName $t.TaskName -ErrorAction SilentlyContinue }
    if (-not $tasks) { Say "no autostart task found: cua-driver starts again with the next session or call" }
}

function Disable-Telemetry {
    $cfgDir = Join-Path $profileDir '.cua-driver'
    $cfg = Join-Path $cfgDir 'config.json'
    $obj = @{}
    AssertTree; AssertPlain $cfg
    if (Test-Path $cfg) {
        try { $j = Get-Content $cfg -Raw | ConvertFrom-Json; foreach ($p in $j.PSObject.Properties) { $obj[$p.Name] = $p.Value } } catch { Say "config.json unreadable, rewriting it with telemetry off only" }
    }
    $obj['telemetry_enabled'] = $false
    $text = ($obj | ConvertTo-Json -Depth 5)
    if (Test-Path -LiteralPath $cfg) { Remove-Item -LiteralPath $cfg -Force }   # new file: never write through a hard link
    [IO.File]::WriteAllText($cfg, $text, (New-Object Text.UTF8Encoding($false)))
    Say "telemetry off ($cfg)"
}

if ($Rollback) {
    if (-not (Test-Path $prevFile)) { Fail "no current.previous: nothing to roll back to" }
    AssertPlain $prevFile
    $prev = (Get-Content -LiteralPath $prevFile -Raw).Trim()
    $relRoot = (Resolve-Path -LiteralPath $releases).Path.TrimEnd('\') + '\'
    if (-not $prev.StartsWith($relRoot, [StringComparison]::OrdinalIgnoreCase) -or $prev.Substring($relRoot.Length) -notmatch '^\d+\.\d+\.\d+-[A-Za-z0-9_-]+$') { Fail "current.previous does not name a release folder under $releases" }
    AssertPlain $prev
    if (-not (Test-Path (Join-Path $prev 'cua-driver.exe'))) { Fail "previous release $prev is missing" }
    SwitchTo $prev
    Restart-Driver
    Say ("rolled back to " + (ExeVersion $current))
    Quit 0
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
if ($installedDir -and ((Resolve-Path $installedDir).Path -eq $dest)) { Say "already installed"; if (-not $Check) { Disable-Telemetry }; Quit 0 }

# ---- download and verify (in the admin-only work folder, never in a folder the user can write)
$stage = Join-Path $work ("stage-" + $Version)
RemoveTree $stage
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
    $sig = Get-AuthenticodeSignature -LiteralPath $exe.FullName
    if (-not (SignatureOk $exe.FullName)) { Fail ("signature not valid: " + $sig.Status + " " + $sig.SignerCertificate.Subject) }
    Say ("signature ok: " + $sig.SignerCertificate.Subject)
    $v = ExeVersion $exe.Directory.FullName
    if ($v -notmatch [regex]::Escape($Version)) { Fail "unpacked binary reports '$v'" }
    if ($Check) { Say "check only: $v verified, nothing changed"; Quit 0 }
    AssertTree
    RemoveTree $dest
    # copy, not move: the release folder takes the rights of the user's folder (a move would keep the admin-only ACL)
    Copy-Item -LiteralPath $exe.Directory.FullName -Destination $dest -Recurse
    if (-not (SignatureOk (Join-Path $dest 'cua-driver.exe'))) { RemoveTree $dest; Fail "signature check failed after copying to $dest" }
    SwitchTo $dest
    Disable-Telemetry
    Restart-Driver
    Say ("updated: " + (ExeVersion $current) + "; roll back with -Rollback")
}
finally {
    RemoveTree $stage
}
Quit 0
