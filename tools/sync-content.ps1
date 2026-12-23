<#
.SYNOPSIS
  Mirror content/ into src/Mahjong.Client/content/ (Godot reads it as res://content/).
.DESCRIPTION
  Source is read-only: content/tables/*.bytes and content/manifest.json are never modified. Extra target files are deleted; reruns are idempotent.
  Scope: all top-level *.json plus tables/, art/, fonts/, audio/.
.PARAMETER RepoRoot
  Repo root; defaults to the parent of the script directory.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
)
$ErrorActionPreference = 'Stop'

$src = Join-Path $RepoRoot 'content'
$dst = Join-Path $RepoRoot 'src/Mahjong.Client/content'
if (-not (Test-Path $src)) { Write-Error "content not found: $src"; exit 1 }
New-Item -ItemType Directory -Force $dst | Out-Null

# robocopy exit codes 0-7 are success, >=8 is failure
function Invoke-Mirror([string[]]$RoboArgs) {
    & robocopy @RoboArgs /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { Write-Error "robocopy failed ($LASTEXITCODE): $($RoboArgs -join ' ')"; exit 1 }
}

foreach ($d in 'tables', 'art', 'fonts', 'audio') {
    $s = Join-Path $src $d
    if (Test-Path $s) { Invoke-Mirror @($s, (Join-Path $dst $d), '/MIR', '/XF', '*.import', '*.uid') }
    elseif (Test-Path (Join-Path $dst $d)) { Remove-Item (Join-Path $dst $d) -Recurse -Force }
}

$jsons = Get-ChildItem $src -File -Filter *.json
foreach ($old in Get-ChildItem $dst -File -Filter *.json) {
    if ($jsons.Name -notcontains $old.Name) { Remove-Item $old.FullName -Force }
}
foreach ($j in $jsons) {
    $target = Join-Path $dst $j.Name
    if (-not (Test-Path $target) -or (Get-FileHash $j.FullName).Hash -ne (Get-FileHash $target).Hash) {
        Copy-Item $j.FullName $target -Force
    }
}
# stray top-level target files (Godot-generated .import/.uid are kept)
foreach ($old in Get-ChildItem $dst -File) {
    if ($old.Extension -in '.json', '.import', '.uid') { continue }
    Remove-Item $old.FullName -Force
}

$count = (Get-ChildItem $dst -Recurse -File | Where-Object { $_.Extension -notin '.import', '.uid' }).Count
"synced content -> $dst ($count files)"
exit 0
