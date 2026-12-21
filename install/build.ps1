# On the build machine (.NET 8 SDK plus the C++ build tools): publish the two programs and the starter kraft-start.exe
# ahead of time (NativeAOT, one native file each), zip them, write the SHA-256 next to the zip
# -Root: folder containing agent\ (default: folder of this script, where it lies after build-remote.sh upload; in the repo -Root .)
param([string]$Root = (Split-Path -Parent $MyInvocation.MyCommand.Path))
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path $Root).Path
$out = Join-Path $root 'out'
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = 'C:\Program Files\dotnet\dotnet.exe' }
& $dotnet publish (Join-Path $root 'agent\Kraft.csproj') -c Release -o $out -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish kraft failed (NativeAOT needs the C++ build tools: Visual Studio Build Tools, workload "Desktop development with C++")' }
& $dotnet publish (Join-Path $root 'agent\w\KraftW.csproj') -c Release -o $out -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish kraftw failed' }
# starter of the agent task (NativeAOT: link.exe from "Desktop development with C++" or the VS Build Tools)
& $dotnet publish (Join-Path $root 'agent\start\KraftStart.csproj') -c Release -o $out -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish kraft-start failed (NativeAOT needs the C++ build tools: Visual Studio Build Tools, workload "Desktop development with C++")' }
if (-not (Test-Path (Join-Path $out 'kraft-start.exe'))) { throw 'kraft-start.exe missing after publish' }
foreach ($f in 'LICENSE', 'THIRD-PARTY-NOTICES.txt') {
  $src = Join-Path $root $f
  if (-not (Test-Path $src)) { throw ($f + ' missing') }
  Copy-Item $src $out -Force
}
# local installation without a Linux controller (install\install-local.ps1 and what it needs)
$inst = Join-Path $out 'install'
New-Item -ItemType Directory -Force $inst | Out-Null
foreach ($f in 'install-local.ps1', 'install.ps1', 'safe-base.ps1') {
  $src = Join-Path $root ('install\' + $f)
  if (-not (Test-Path $src)) { throw ('install\' + $f + ' missing') }
  Copy-Item $src $inst -Force
}
$zip = Join-Path $root 'cua-kraft.zip'
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip
# the checksum belongs to the build (release asset and install/deploy.sh): lower-case hex, like sha256sum
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($zip + '.sha256', $hash + '  cua-kraft.zip' + "`n", (New-Object Text.UTF8Encoding($false)))
Write-Output ('zip ' + (Get-Item $zip).Length + ' bytes, SHA-256 ' + $hash.ToUpperInvariant())
