# Start a program in the interactive session of the SSH user (scheduled task, runs once, then removed).
# Like a user would start it: not elevated (-Elevated: highest privileges, e.g. an installer without UAC prompt).
#   open-user.ps1 -Exe msedge -Arguments '--user-data-dir=... https://...'      -Exe msedge resolves the Edge path
param([Parameter(Mandatory)][string]$Exe, [string]$Arguments = '', [switch]$Elevated)
if ($Exe -eq 'msedge') { $Exe = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe').'(default)' }
$name = 'kraft-live-test-open'
$a = New-ScheduledTaskAction -Execute $Exe -Argument $Arguments
$p = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel $(if ($Elevated) { 'Highest' } else { 'Limited' })
Register-ScheduledTask -TaskName $name -Action $a -Principal $p -Force | Out-Null
Start-ScheduledTask -TaskName $name
Start-Sleep 2
Unregister-ScheduledTask -TaskName $name -Confirm:$false
"started $Exe"
