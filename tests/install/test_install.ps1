# Installer test (Windows, elevated; CI job "package and installer" after the package step):
#  1. icacls fails -> install.ps1 stops with a clear message and never reports success (the ACL would stay open)
#  2. real icacls  -> installed, bin contains the native starter kraft-start.exe and no start-agent.vbs
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tests\install\test_install.ps1 -Zip cua-kraft.zip [-BaseDir C:\kraft-test]
param([Parameter(Mandatory = $true)][string]$Zip, [string]$BaseDir = 'C:\kraft-install-test')
$ErrorActionPreference = 'Stop'
$inst = (Resolve-Path (Join-Path $PSScriptRoot '..\..\install\install.ps1')).Path
$zipPath = (Resolve-Path $Zip).Path
$h = (Get-FileHash $zipPath -Algorithm SHA256).Hash
$instance = 'kraft-install-test'
$extra = @{}
# installers up to 0.7.0 took the VBScript starter as a separate file
if ((Get-Command $inst).Parameters.ContainsKey('Starter')) {
  $st = Join-Path $env:TEMP 'kraft-test-starter.vbs'; Set-Content $st "' test"
  $extra = @{ Starter = $st; StarterSha256 = (Get-FileHash $st -Algorithm SHA256).Hash }
}
$fail = 0
function Check($ok, $what) { if ($ok) { Write-Output ('ok   ' + $what) } else { Write-Output ('FAIL ' + $what); $script:fail++ } }
function Clean { if (Test-Path $BaseDir) { cmd /c rmdir /s /q "$BaseDir" } }

Clean
# 1. icacls fails (a function takes precedence over icacls.exe for "& icacls.exe")
function global:icacls.exe { $global:LASTEXITCODE = 1332; 'No mapping between account names and security IDs was done.' }
try { $out = @(& $inst -Zip $zipPath -Sha256 $h -NoTask -Instance $instance -BaseDir $BaseDir @extra 2>&1 | ForEach-Object { "$_" }) }
finally { Remove-Item function:\icacls.exe -ErrorAction SilentlyContinue }
Check (-not ($out -like 'installed, package*')) 'icacls failure: no success line'
Check ($out -like 'icacls failed (exit 1332)*') 'icacls failure: reported with exit code'
Check (-not (Test-Path (Join-Path $BaseDir "$instance\bin\kraftw.exe"))) 'icacls failure: nothing installed'
if ($fail) { $out | ForEach-Object { '  | ' + $_ } }

# 2. normal installation
Clean
$out = @(& $inst -Zip $zipPath -Sha256 $h -NoTask -Instance $instance -BaseDir $BaseDir @extra 2>&1 | ForEach-Object { "$_" })
Check ($out -like ('installed, package ' + $h + '*')) 'real icacls: installed'
Check (Test-Path (Join-Path $BaseDir "$instance\bin\kraft-start.exe")) 'starter kraft-start.exe in bin'
Check (-not (Test-Path (Join-Path $BaseDir "$instance\bin\start-agent.vbs"))) 'no VBScript in bin'
$acl = Get-Acl (Join-Path $BaseDir $instance)
# by SID, so the check does not depend on the language of the account names (Users, Authenticated Users, Everyone)
$userSids = 'S-1-5-32-545', 'S-1-5-11', 'S-1-1-0'
$writable = $acl.Access | Where-Object {
  try { $sid = $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } catch { $sid = '' }
  $userSids -contains $sid -and $_.FileSystemRights -match 'Write|Modify|FullControl'
}
Check (-not $writable) 'program folder not writable by users'
Clean
if ($fail) { Write-Output ("$fail check(s) failed"); exit 1 }
Write-Output 'all installer checks passed'
