# Downloads the tools under test and a private Python into one folder. Every download must match the SHA-256 pinned
# below (taken from the checksums published with each release; Python's matches the MD5 on python.org); agent-desktop
# and Cua Driver are also checked against the checksum file of their release. Other versions need their -*Sha256.
# Windows PowerShell 5.1 or later; no administrator rights needed.
#   powershell -ExecutionPolicy Bypass -File bench\setup.ps1 [-Dir <folder>] [-Kraft <path to cua-kraft.zip>]
param(
  [string]$Dir = (Join-Path $PSScriptRoot 'tools'),
  [string]$Kraft = '',
  [string]$PythonVersion = '3.12.8',
  [string]$PythonSha256 = '8d3f33be9eb810f23c102f08475af2854e50484b8e4e06275e937be61ce3d2fb',
  [string]$AgentDesktopVersion = '1.4.1',
  [string]$AgentDesktopSha256 = '6eedf935ad62b73bd8fe2ce029d870694455f9a0b26bc5a548d4e0eebf8a0f7d',
  [string]$CuaDriverVersion = '0.82.1',
  [string]$CuaDriverSha256 = '3c5741ef99ad6c07d98cb4771babe77e0eff175fd32af9660fe980117937d202'
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
New-Item -ItemType Directory -Force $Dir | Out-Null

function Get-File([string]$Url, [string]$Path) {
  if (-not (Test-Path $Path)) { Invoke-WebRequest $Url -OutFile $Path -UseBasicParsing }
  return (Get-FileHash $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Get-Text([string]$Url) {
  $c = (Invoke-WebRequest $Url -UseBasicParsing).Content
  if ($c -is [byte[]]) { $c = [Text.Encoding]::ASCII.GetString($c) }
  return $c
}
function Pinned([string]$Name, [string]$Actual, [string]$Want) {
  if (-not $Want) { throw "no SHA-256 given for $Name (pass the matching -*Sha256 parameter)" }
  if ($Want.ToLowerInvariant() -ne $Actual) { throw "checksum mismatch for ${Name}: $Actual, expected $Want" }
}
function Expect([string]$Name, [string]$Actual, [string]$Sums) {
  $line = $Sums -split "`n" | Where-Object { $_ -match ('[ *]' + [regex]::Escape($Name) + '\s*$') } | Select-Object -First 1
  if (-not $line) { throw "no checksum published for $Name" }
  $want = ($line.Trim() -split '\s+')[0].ToLowerInvariant()
  if ($want -ne $Actual) { throw "checksum mismatch for ${Name}: $Actual, expected $want" }
  "  verified $Name"
}

# Python (embeddable package): runs the benchmark scripts
$py = Join-Path $Dir 'python'
if (-not (Test-Path (Join-Path $py 'python.exe'))) {
  $zip = Join-Path $Dir "python-$PythonVersion-embed-amd64.zip"
  $h = Get-File "https://www.python.org/ftp/python/$PythonVersion/python-$PythonVersion-embed-amd64.zip" $zip
  Pinned "python-$PythonVersion-embed-amd64.zip" $h $PythonSha256
  "  verified python-$PythonVersion-embed-amd64.zip"
  Expand-Archive $zip $py -Force
}

# agent-desktop (vercel-labs/agent-desktop), native archive with its helper
$ad = Join-Path $Dir 'agent-desktop'
if (-not (Test-Path (Join-Path $ad 'agent-desktop.exe'))) {
  $base = "https://github.com/vercel-labs/agent-desktop/releases/download/v$AgentDesktopVersion/"
  $name = "agent-desktop-v$AgentDesktopVersion-x86_64-pc-windows-msvc.tar.gz"
  $f = Join-Path $Dir $name
  $h = Get-File ($base + $name) $f
  Pinned $name $h $AgentDesktopSha256
  Expect $name $h (Get-Text ($base + 'checksums.txt'))
  New-Item -ItemType Directory -Force $ad | Out-Null
  tar.exe -xzf $f -C $ad
  $exe = Get-ChildItem $ad -Recurse -Filter agent-desktop.exe | Select-Object -First 1
  if ($exe.DirectoryName -ne $ad) { Get-ChildItem $exe.DirectoryName | Move-Item -Destination $ad -Force }
}

# Cua Driver (trycua/cua, cua-driver-rs), portable Windows archive
$cd = Join-Path $Dir 'cua-driver'
if (-not (Get-ChildItem $cd -Recurse -Filter cua-driver.exe -ErrorAction SilentlyContinue)) {
  $base = "https://github.com/trycua/cua/releases/download/cua-driver-rs-v$CuaDriverVersion/"
  $name = "cua-driver-rs-$CuaDriverVersion-windows-x86_64.zip"
  $f = Join-Path $Dir $name
  $h = Get-File ($base + $name) $f
  Pinned $name $h $CuaDriverSha256
  Expect $name $h (Get-Text ($base + 'SHA256SUMS'))
  Expand-Archive $f $cd -Force
}

# cua-kraft: the release package (or a local build) unpacked beside them
$kd = Join-Path $Dir 'cua-kraft'
if ($Kraft) {
  if (Test-Path $kd) { Remove-Item -Recurse -Force $kd }
  Expand-Archive $Kraft $kd -Force
}

'tools in ' + $Dir
Get-ChildItem $Dir -Recurse -Include agent-desktop.exe, cua-driver.exe, kraft.exe, python.exe |
  ForEach-Object { '  ' + $_.FullName.Substring($Dir.Length + 1) + '  ' + $_.Length + ' bytes' }
