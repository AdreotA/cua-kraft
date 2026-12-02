# Install cua-kraft on THIS Windows machine from a release package, without a Linux controller.
# Run in an elevated PowerShell (Run as administrator), from the extracted package:
#   powershell -ExecutionPolicy Bypass -File .\install\install-local.ps1 -Zip <path>\cua-kraft-<version>-win-x64.zip [-Sha256 <hash from the release notes>]
# Does the same as install/deploy.sh does over SSH: checks/creates the base folder admin-only (safe-base.ps1), copies the
# package, installer and starter into the admin-only program folder FIRST, hashes those copies and runs install.ps1
# with them (a non-elevated process cannot swap them in between). The agent task is registered for the current user.
# Afterwards it prints the command an MCP client uses to reach the agent (see README, "Quick start").
param([Parameter(Mandatory = $true)][string]$Zip, [string]$Sha256 = '',
      [string]$Instance = 'cua-kraft', [string]$BaseDir = 'C:\Tools')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  Write-Output 'Run this in an elevated PowerShell (Run as administrator).'; exit 1
}
if ($Instance -cnotmatch '^[a-z0-9][a-z0-9-]{0,39}$') { Write-Output 'Instance name invalid'; exit 1 }
if ($BaseDir -cnotmatch '^[A-Za-z]:(\\[A-Za-z0-9_-]+)+$') { Write-Output 'BaseDir invalid (e.g. C:\Tools)'; exit 1 }
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
foreach ($f in 'install.ps1', 'safe-base.ps1', 'start-agent.vbs') {
  if (-not (Test-Path (Join-Path $here $f))) { Write-Output ($f + ' missing next to install-local.ps1'); exit 1 }
}
if (-not (Test-Path -LiteralPath $Zip)) { Write-Output ('Package not found: ' + $Zip); exit 1 }

# base folder: missing levels admin-only, no parent writable/deletable by non-admins (exit 3 with the reason)
. (Join-Path $here 'safe-base.ps1')
Assert-SafeBase $BaseDir
$root = Join-Path $BaseDir $Instance
New-Item -ItemType Directory -Force $root | Out-Null
& icacls.exe $root /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' /C /Q | Out-Null
& icacls.exe $root /setowner '*S-1-5-32-544' /C /Q | Out-Null
$up = Join-Path $root 'upload'
if (Test-Path $up) { Remove-Item -Recurse -Force $up }
New-Item -ItemType Directory -Force $up | Out-Null

# copies in the admin-only folder; hashes are taken from these copies
$z = Join-Path $up 'paket.zip'; Copy-Item -LiteralPath $Zip $z
$s = Join-Path $up 'start-agent.vbs'; Copy-Item (Join-Path $here 'start-agent.vbs') $s
$i = Join-Path $up 'install.ps1'; Copy-Item (Join-Path $here 'install.ps1') $i
$zh = (Get-FileHash $z -Algorithm SHA256).Hash
if ($Sha256 -and $zh -ne $Sha256.ToUpper()) { Write-Output ('Package hash ' + $zh + ' does not match -Sha256'); Remove-Item -Recurse -Force $up; exit 1 }
$sh = (Get-FileHash $s -Algorithm SHA256).Hash

& $i -Zip $z -Sha256 $zh -Starter $s -StarterSha256 $sh -Instance $Instance -BaseDir $BaseDir
$rc = $LASTEXITCODE
Remove-Item -Recurse -Force $up -ErrorAction SilentlyContinue
if ($rc -ne 0 -and $null -ne $rc) { Write-Output ('install.ps1 failed (exit ' + $rc + ')'); exit $rc }

$exe = Join-Path $root 'bin\kraft.exe'
Write-Output ''
Write-Output ('Installed. Allowlist and launch entries: ' + (Join-Path $root 'config.json') + ' (edit elevated).')
Write-Output 'MCP clients reach the agent through an elevated SSH logon to this machine (the pipe accepts only elevated'
Write-Output 'callers), e.g. in claude_desktop_config.json:'
$cfg = [ordered]@{ mcpServers = [ordered]@{ kraft = [ordered]@{ command = 'ssh'
      args = @('-T', '-o', 'BatchMode=yes', ($env:USERNAME + '@localhost'), ($exe + ' bridge')) } } }
Write-Output ($cfg | ConvertTo-Json -Depth 5)
