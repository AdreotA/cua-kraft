$ErrorActionPreference='Stop'
$d = Split-Path -Parent $MyInvocation.MyCommand.Path   # build folder with KraftTest.wxs, readme.txt, license.rtf
Set-Location $d
if (-not (Test-Path "$d\tools\wix.exe")) { dotnet tool install wix --version 5.0.2 --tool-path "$d\tools" | Out-Host }
& "$d\tools\wix.exe" extension add -g WixToolset.UI.wixext/5.0.2 | Out-Host
& "$d\tools\wix.exe" build KraftTest.wxs -ext WixToolset.UI.wixext -arch x64 -o KraftTest.msi | Out-Host
Get-FileHash KraftTest.msi | % { "$($_.Hash) $((Get-Item KraftTest.msi).Length)" }
