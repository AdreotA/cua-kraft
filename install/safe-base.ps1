# Check the base folder (runs elevated before every installation, embedded by deploy.sh): missing levels of $b are
# created one by one and made writable only by admins. Afterwards no non-admin may delete, rename or change the
# permissions of $b or any parent folder, or (for $b) create anything in it; otherwise a non-elevated program could
# swap the folder and get code run elevated. Owner and rules are read as SIDs (no name resolution); every error
# aborts (exit 3), nothing silently passes.
function Assert-SafeBase([string]$b) {
  $ErrorActionPreference = 'Stop'
  $sid = [Security.Principal.SecurityIdentifier]
  $ok = @('S-1-5-32-544', 'S-1-5-18', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
  try {
    $full = [IO.Path]::GetFullPath($b).TrimEnd('\')
    $missing = @(); $p = $full
    while ($p -and -not (Test-Path -LiteralPath $p)) { $missing = @($p) + $missing; $p = Split-Path $p -Parent }
    foreach ($m in $missing) {
      New-Item -ItemType Directory -Path $m | Out-Null
      & icacls.exe $m /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' /C /Q | Out-Null
      if ($LASTEXITCODE -ne 0) { throw ('icacls ' + $m + ' failed') }
      & icacls.exe $m /setowner '*S-1-5-32-544' /C /Q | Out-Null
      if ($LASTEXITCODE -ne 0) { throw ('icacls setowner ' + $m + ' failed') }
    }
    $bad = @(); $p = $full
    while ($p) {
      $parent = Split-Path $p -Parent
      $acl = Get-Acl -LiteralPath $p
      $own = $acl.GetOwner($sid).Value
      # drive root: only deleting subfolders counts; otherwise delete, permissions, ownership; for $b also create
      $mask = if (-not $parent) { 0x40 } elseif ($p -eq $full) { 0xD0046 } else { 0xD0040 }
      if ($parent -and $ok -notcontains $own) { $bad += ($p + ': owner ' + $own) }
      foreach ($a in $acl.GetAccessRules($true, $true, $sid)) {
        if ($a.AccessControlType -ne 'Allow' -or ($a.PropagationFlags -band 2)) { continue }
        $r = [int64]$a.FileSystemRights
        if ($r -band 0x50000000) { $r = $r -bor 0xD0046 }
        if ($ok -notcontains $a.IdentityReference.Value -and ($r -band $mask)) { $bad += ($p + ': ' + $a.IdentityReference.Value + ' ' + $a.FileSystemRights) }
      }
      $p = $parent
    }
  } catch { Write-Output ('Base folder unsafe: check failed: ' + $_.Exception.Message); exit 3 }
  if ($bad.Count -gt 0) {
    Write-Output ('Base folder unsafe: ' + ($bad -join '; '))
    # typical case: C:\Tools already exists, created normally (users may change or delete it)
    Write-Output ('Fix: pass -BaseDir with a folder that does not exist yet (e.g. -BaseDir C:\KraftTools); it is created admin-only. ' +
      'Or make the named folders admin-only yourself (owner Administrators, no write/delete for users) if nothing else needs them writable.')
    exit 3
  }
}
