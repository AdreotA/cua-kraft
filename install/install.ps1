# Install/update cua-kraft from a finished package (built with install/build-remote.sh).
# Usage: install/deploy.sh (uploads this script, verifies it via SHA-256 and runs it with -Zip and -Sha256).
# -BaseDir (default C:\Tools) and -Instance select the program folder <BaseDir>\<Instance>, pipe \\.\pipe\<Instance> and
# task <Instance>-agent;
# default cua-kraft. Two instances do not interfere (own folder, own pipe, own task, own log).
# The hash comes as an argument from the controller (Linux): a package swapped in the user profile is rejected.
# The task starts bin\kraft-start.exe from the verified package (it replaces start-agent.vbs).
param([Parameter(Mandatory = $true)][string]$Zip, [Parameter(Mandatory = $true)][string]$Sha256, [switch]$NoTask,
      [string]$Instance = 'cua-kraft', [string]$BaseDir = 'C:\Tools')
$ErrorActionPreference = 'Stop'
if ($Instance -cnotmatch '^[a-z0-9][a-z0-9-]{0,39}$') { Write-Output 'Instance name invalid'; exit 1 }
# no spaces and no ".." (the path appears unquoted in the bridge command "cmd /c <BaseDir>\<Instance>\bin\kraft.exe bridge")
if ($BaseDir -cnotmatch '^[A-Za-z]:(\\[A-Za-z0-9_-]+)+$') { Write-Output 'BaseDir invalid (e.g. C:\Tools)'; exit 1 }
$root = $BaseDir + '\' + $Instance
$task = $Instance + '-agent'
$bin = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $root | Out-Null
New-Item -ItemType Directory -Force (Join-Path $root 'logs') | Out-Null
$log = Join-Path $root 'logs\install.log'
function L($m) { Add-Content -Path $log -Value ((Get-Date -Format s) + ' ' + $m); Write-Output $m }
# icacls is an external program: $ErrorActionPreference does not stop on its errors. A failed ACL change must stop
# the installation (otherwise it continues with open rights).
function Invoke-Icacls {
  $ErrorActionPreference = 'Continue'   # Windows PowerShell 5.1 would turn icacls' stderr into a bare exception
  $o = & icacls.exe @args 2>&1
  if ($LASTEXITCODE -ne 0) {
    L ('icacls failed (exit ' + $LASTEXITCODE + '): icacls ' + ($args -join ' ') + ': ' + (($o | Out-String).Trim() -replace '\s+', ' '))
    L 'Installation aborted: the program folder could not be secured'
    exit 1
  }
}

# Copy the package into a folder writable only by admins, verify and extract it THERE
$stage = Join-Path $root 'stage'
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage | Out-Null
$z = Join-Path $stage 'package.zip'
Copy-Item $Zip $z
$h = (Get-FileHash $z -Algorithm SHA256).Hash
if ($h -ne $Sha256.ToUpper()) { L ('Hash mismatch: ' + $h); Remove-Item -Recurse -Force $stage; exit 1 }

# Secure the program folder BEFORE anything executable goes in: admins/SYSTEM full, users read, owner admins
Invoke-Icacls $root /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' /C /Q
Invoke-Icacls $root /setowner '*S-1-5-32-544' /T /C /Q
Invoke-Icacls (Join-Path $root '*') /reset /T /C /Q

$new = Join-Path $root 'bin-new'
if (Test-Path $new) { Remove-Item -Recurse -Force $new }
Expand-Archive -Path $z -DestinationPath $new
foreach ($f in 'kraftw.exe', 'kraft-start.exe') { if (-not (Test-Path (Join-Path $new $f))) { L ('Package without ' + $f); exit 1 } }

# stop the running agent (files are locked otherwise)
if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) { Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue }
Get-Process kraft, kraftw, kraft-start -ErrorAction SilentlyContinue | Where-Object { $_.Path -like ($bin + '\*') } | Stop-Process -Force
Start-Sleep -Milliseconds 500
# previous versions: bin-<word>-yyyyMMdd-HHmmss (older releases used another word), newest first by time stamp
function Get-Backups { Get-ChildItem $root -Directory | Where-Object { $_.Name -match '^bin-[a-z]+-\d{8}-\d{6}$' } |
  Sort-Object { $_.Name.Substring($_.Name.Length - 15) } -Descending }
if (Test-Path $bin) {
  Get-Backups | Select-Object -Skip 1 | Remove-Item -Recurse -Force
  # processes release files and folders (working directory) only after a short time: try several times
  $oldName = Join-Path $root ('bin-old-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
  $err = ''
  for ($i = 0; $i -lt 10 -and (Test-Path $bin); $i++) {
    try { Move-Item $bin $oldName -ErrorAction Stop } catch { $err = $_.Exception.Message; Start-Sleep -Milliseconds 500 }
  }
  if (Test-Path $bin) {
    $users = Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like ($bin + '\*') -or $_.Name -in 'mmc.exe', 'wscript.exe' } |
      ForEach-Object { $_.Name + ':' + $_.ProcessId }
    L ('Swap failed: bin is in use, old version stays (possible users: ' + ($users -join ', ') + '): ' + $err)
    Remove-Item -Recurse -Force $new, $stage; exit 1
  }
}
try { Move-Item $new $bin }
catch {
  # swap failed: put the old version back so the task and bridge keep working
  $old = Get-Backups | Select-Object -First 1
  if ($old -and -not (Test-Path $bin)) { Move-Item $old.FullName $bin }
  L ('Swap failed, old version stays: ' + $_.Exception.Message); exit 1
}
Remove-Item -Recurse -Force $stage
Invoke-Icacls (Join-Path $root '*') /reset /T /C /Q
L ('installed, package ' + $h + ', kraft.exe ' + (Get-FileHash (Join-Path $bin 'kraft.exe')).Hash)

# configuration (only created if missing; an administrator maintains the allowlist and profiles in config.d, elevated)
$cfg = Join-Path $root 'config.json'
if (-not (Test-Path $cfg)) {
  $mmc = 'C:\\Windows\\System32\\mmc.exe'
  $json = '{' + "`n" +
    '  "instance": "' + $Instance + '",' + "`n" +
    '  "allow": ["mmc.exe"],' + "`n" +
    '  "idle_minutes": 15,' + "`n" +
    '  "launch": {' + "`n" +
    '    "eventvwr": ["' + $mmc + '", "eventvwr.msc"],' + "`n" +
    '    "certmgr": ["' + $mmc + '", "certmgr.msc"],' + "`n" +
    '    "services": ["' + $mmc + '", "services.msc"]' + "`n" +
    '  }' + "`n" + '}' + "`n"
  [IO.File]::WriteAllText($cfg, $json, (New-Object Text.UTF8Encoding($false)))
  L ('Config created: ' + $cfg)
}
# profile folder: created if missing (existing profiles stay untouched); inherits the admin-only ACL of the root
# (the /reset below), so it is changeable only elevated, like config.json
$cd = Join-Path $root 'config.d'
if (-not (Test-Path $cd)) { New-Item -ItemType Directory $cd | Out-Null; L ('Profile folder created: ' + $cd) }
Invoke-Icacls (Join-Path $root '*') /reset /T /C /Q
# the config must match the instance, otherwise the agent would talk to another instance's pipe/task
$ci = 'cua-kraft'
$cm = Select-String -Path $cfg -Pattern '"instance"\s*:\s*"([a-z0-9-]+)"'
if ($cm) { $ci = $cm.Matches[0].Groups[1].Value }
if ($ci -ne $Instance) { L ('Config instance ' + $ci + ' does not match ' + $Instance); exit 1 }
$acl = Get-Acl $root
L ('ACL: ' + (($acl.Access | ForEach-Object { $_.IdentityReference.Value + '=' + $_.FileSystemRights }) -join '; ') + ' owner ' + $acl.Owner)

if (-not $NoTask) {
  # native starter from the admin folder (removes CORECLR_/DOTNET_ variables), working directory System32 (not the user profile)
  $act = New-ScheduledTaskAction -Execute (Join-Path $bin 'kraft-start.exe') -WorkingDirectory 'C:\Windows\System32'
  $pr = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
  $set = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Days 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
  Register-ScheduledTask -TaskName $task -Action $act -Principal $pr -Settings $set -Force `
    -Description ('cua-kraft Agent (UIA, Pipe ' + $Instance + '). Started only on demand by kraft.exe bridge, exits after idle time.') | Out-Null
  L ('Task ' + $task + ' registered for ' + $env:USERDOMAIN + '\' + $env:USERNAME + ' (kraft-start.exe from bin, no trigger; the agent runs on this account''s desktop only)')
} else {
  # until 0.7.0 the task ran bin\start-agent.vbs, which a new package no longer contains
  $t = Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
  if ($t -and ($t.Actions | Where-Object { $_.Execute -notlike '*\kraft-start.exe' })) {
    L ('Warning: task ' + $task + ' still uses the old starter (start-agent.vbs); run the installation once without -NoTask')
  }
}
