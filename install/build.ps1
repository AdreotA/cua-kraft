# On the build machine (.NET 8 SDK): publish both programs self-contained and zip them
# -Root: folder containing agent\ (default: folder of this script, where it lies after build-remote.sh upload; in the repo -Root .)
param([string]$Root = (Split-Path -Parent $MyInvocation.MyCommand.Path))
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path $Root).Path
$out = Join-Path $root 'out'
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = 'C:\Program Files\dotnet\dotnet.exe' }
& $dotnet publish (Join-Path $root 'agent\Kraft.csproj') -c Release -o $out -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish kraft failed' }
& $dotnet publish (Join-Path $root 'agent\w\KraftW.csproj') -c Release -o $out -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish kraftw failed' }
foreach ($f in 'LICENSE', 'THIRD-PARTY-NOTICES.txt') {
  $src = Join-Path $root $f
  if (-not (Test-Path $src)) { throw ($f + ' missing') }
  Copy-Item $src $out -Force
}
# local installation without a Linux controller (install\install-local.ps1 and what it needs)
$inst = Join-Path $out 'install'
New-Item -ItemType Directory -Force $inst | Out-Null
foreach ($f in 'install-local.ps1', 'install.ps1', 'safe-base.ps1', 'start-agent.vbs') {
  $src = Join-Path $root ('install\' + $f)
  if (-not (Test-Path $src)) { throw ('install\' + $f + ' missing') }
  Copy-Item $src $inst -Force
}
$zip = Join-Path $root 'cua-kraft.zip'
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip
Write-Output ('zip ' + (Get-Item $zip).Length + ' bytes, SHA-256 ' + (Get-FileHash $zip).Hash)
