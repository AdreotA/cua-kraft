# Install cua-kraft on THIS Windows machine from a release package, without a Linux controller.
# Run in an elevated PowerShell (Run as administrator), from the extracted package:
#   powershell -ExecutionPolicy Bypass -File .\install\install-local.ps1 -Zip <path>\cua-kraft-<version>-win-x64.zip -Sha256 <hash from the release notes>
# Checks/creates the base folder admin-only (safe-base.ps1), copies the package into the admin-only program folder,
# verifies the copy against -Sha256 and takes install.ps1 from that verified copy (not from the
# extracted folder, which any process of the user can change). Only this script and safe-base.ps1 run from the
# extracted folder: verify the zip (Get-FileHash) before extracting it. The agent task is registered for the current
# user (refused if another account owns the desktop). Afterwards it prints the MCP client entry (see README, "Quick start").
param([Parameter(Mandatory = $true)][string]$Zip, [Parameter(Mandatory = $true)][string]$Sha256,
      [string]$Instance = 'cua-kraft', [string]$BaseDir = 'C:\Tools')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  Write-Output 'Run this in an elevated PowerShell (Run as administrator).'; exit 1
}
if ($Instance -cnotmatch '^[a-z0-9][a-z0-9-]{0,39}$') { Write-Output 'Instance name invalid'; exit 1 }
if ($BaseDir -cnotmatch '^[A-Za-z]:(\\[A-Za-z0-9_-]+)+$') { Write-Output 'BaseDir invalid (e.g. C:\Tools)'; exit 1 }
if ($Sha256 -cnotmatch '^[0-9A-Fa-f]{64}$') { Write-Output 'Sha256 must be the 64 hex digits from the release notes'; exit 1 }
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not (Test-Path -LiteralPath (Join-Path $here 'safe-base.ps1'))) { Write-Output 'safe-base.ps1 missing next to install-local.ps1'; exit 1 }
if (-not (Test-Path -LiteralPath $Zip)) { Write-Output ('Package not found: ' + $Zip); exit 1 }
# The agent task runs as the account of THIS elevated session, on that account's own desktop, and its pipe accepts only
# that account. Elevated with a separate admin account (credentials at the UAC prompt), that account has no desktop of its
# own and the agent would never run: refuse with the reason instead of installing something unusable.
$self = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$desk = @()
try {
  $desk = @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" | ForEach-Object {
    $o = Invoke-CimMethod -InputObject $_ -MethodName GetOwner; if ($o.User) { $o.Domain + '\' + $o.User } })
} catch { }
if ($desk.Count -gt 0 -and $desk -notcontains $self) {
  Write-Output ('This PowerShell runs as ' + $self + ', which has no desktop session here (desktops: ' + (($desk | Sort-Object -Unique) -join ', ') + ').')
  Write-Output 'cua-kraft runs its agent on the installing account''s own desktop: install from the account you work in, and that'
  Write-Output 'account must be an administrator (a separate admin account entered at the UAC prompt does not work).'
  exit 1
}

# base folder: missing levels admin-only, no parent writable/deletable by non-admins (exit 3 with the reason)
. (Join-Path $here 'safe-base.ps1')
Assert-SafeBase $BaseDir
$root = Join-Path $BaseDir $Instance
New-Item -ItemType Directory -Force $root | Out-Null
# icacls is an external program: check its exit code, never continue with an unsecured program folder
foreach ($a in @(@($root, '/inheritance:r', '/grant:r', '*S-1-5-32-544:(OI)(CI)F', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-545:(OI)(CI)RX', '/C', '/Q'),
                 @($root, '/setowner', '*S-1-5-32-544', '/C', '/Q'))) {
  $ErrorActionPreference = 'Continue'
  $o = & icacls.exe @a 2>&1
  $ErrorActionPreference = 'Stop'
  if ($LASTEXITCODE -ne 0) {
    Write-Output ('icacls failed (exit ' + $LASTEXITCODE + '): icacls ' + ($a -join ' ') + ': ' + (($o | Out-String).Trim() -replace '\s+', ' '))
    Write-Output 'Installation aborted: the program folder could not be secured'
    exit 1
  }
}
$up = Join-Path $root 'upload'
if (Test-Path -LiteralPath $up) { cmd /c rmdir /s /q "$up" }
New-Item -ItemType Directory -Force $up | Out-Null

# the package copy in the admin-only folder is verified; the installer comes out of that copy
$z = Join-Path $up 'package.zip'
Copy-Item -LiteralPath $Zip -Destination $z
$zh = (Get-FileHash -LiteralPath $z -Algorithm SHA256).Hash
if ($zh -ne $Sha256.ToUpper()) { Write-Output ('Package hash ' + $zh + ' does not match -Sha256'); cmd /c rmdir /s /q "$up"; exit 1 }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$arc = [IO.Compression.ZipFile]::OpenRead($z)
try {
  foreach ($n in @('install.ps1')) {
    $e = $arc.Entries | Where-Object { ($_.FullName -replace '\\', '/') -eq ('install/' + $n) } | Select-Object -First 1
    if (-not $e) { Write-Output ('Package lacks install/' + $n); exit 1 }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($e, (Join-Path $up $n), $true)
  }
} finally { $arc.Dispose() }
$i = Join-Path $up 'install.ps1'

$out = & $i -Zip $z -Sha256 $zh -Instance $Instance -BaseDir $BaseDir
$out | Write-Output
cmd /c rmdir /s /q "$up"
# success only with the installer's own success line for exactly this package (like deploy.sh)
if (-not ($out | Where-Object { $_ -like ('installed, package ' + $zh + '*') })) { Write-Output 'Installation failed (see above)'; exit 1 }

$exe = Join-Path $root 'bin\kraft.exe'
$key = Join-Path $env:USERPROFILE '.ssh\kraft_ed25519'
Write-Output ''
Write-Output ('Installed. Allowlist and launch entries: ' + (Join-Path $root 'config.json') + ' (edit elevated).')
Write-Output 'Next: the local SSH logon from the README (key restricted to the bridge), then this MCP client entry,'
Write-Output 'e.g. in claude_desktop_config.json:'
$cfg = [ordered]@{ mcpServers = [ordered]@{ kraft = [ordered]@{ command = 'ssh'
      args = @('-T', '-i', $key, '-o', 'BatchMode=yes', '-o', 'StrictHostKeyChecking=accept-new', ($env:USERNAME + '@127.0.0.1')) } } }
Write-Output ($cfg | ConvertTo-Json -Depth 5)
Write-Output ('(The key line in administrators_authorized_keys forces: ' + $exe + ' bridge)')
