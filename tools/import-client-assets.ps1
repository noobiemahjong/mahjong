<#
.SYNOPSIS
  One-time read-only copy of legacy Unity art/fonts/audio into content/{art,fonts,audio}, plus three manifest.json files.
.DESCRIPTION
  The legacy tree is strictly read-only (files and .meta spriteBorder); content/manifest.json is never written.
  Target dirs are wiped and rebuilt (idempotent). Nine-patch comes from spriteBorder (Unity: x=left,y=bottom,z=right,w=top).
.PARAMETER RepoRoot
  Repo root; defaults to the parent of the script directory.
.PARAMETER LegacyAssets
  Legacy project Assets directory.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path,
    [string]$LegacyAssets = 'E:\learn\com.loveme.mahjong\Assets'
)
$ErrorActionPreference = 'Stop'

$content = Join-Path $RepoRoot 'content'
if (-not (Test-Path $LegacyAssets)) { throw "legacy assets not found: $LegacyAssets" }

foreach ($d in 'art', 'fonts', 'audio') {
    $p = Join-Path $content $d
    if (Test-Path $p) { Remove-Item $p -Recurse -Force }
}

function Get-NinePatch([string]$file) {
    $meta = "$file.meta"
    if (-not (Test-Path $meta)) { return $null }
    $m = [regex]::Match((Get-Content $meta -Raw), 'spriteBorder:\s*\{x:\s*([\d.]+),\s*y:\s*([\d.]+),\s*z:\s*([\d.]+),\s*w:\s*([\d.]+)\}')
    if (-not $m.Success) { return $null }
    $x = [int][double]$m.Groups[1].Value; $y = [int][double]$m.Groups[2].Value
    $z = [int][double]$m.Groups[3].Value; $w = [int][double]$m.Groups[4].Value
    if (($x + $y + $z + $w) -eq 0) { return $null }
    return , @($x, $w, $z, $y)   # left, top, right, bottom
}

function New-Entries($list, [string]$source, [string]$target, [string]$usage, [bool]$nine) {
    $src = Join-Path $LegacyAssets $source
    if (-not (Test-Path $src -PathType Leaf)) { throw "missing legacy file: $source" }
    $dst = Join-Path $content $target
    New-Item -ItemType Directory -Force (Split-Path $dst) | Out-Null
    Copy-Item $src $dst -Force
    $e = [ordered]@{ source = $source.Replace('\', '/'); target = $target; usage = $usage }
    if ($nine) {
        $np = Get-NinePatch $src
        if ($null -ne $np) { $e.ninePatch = $np }
    }
    $list.Add([pscustomobject]$e) | Out-Null
}

function Write-Manifest($list, [string]$path) {
    $json = ConvertTo-Json -InputObject @($list) -Depth 5 -Compress:$false
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    [IO.File]::WriteAllText($path, ($json -replace "`r`n", "`n") + "`n", [Text.UTF8Encoding]::new($false))
}

$tex = 'Textures'
$art = [System.Collections.Generic.List[object]]::new()

# cards
foreach ($s in 0..3) {
    $dir = Join-Path $LegacyAssets "$tex\Cards\$s"
    foreach ($f in Get-ChildItem $dir -File -Filter *.png | Sort-Object Name) {
        New-Entries $art "$tex\Cards\$s\$($f.Name)" "art/cards/$s/$($f.Name)" "card seat=$s $($f.BaseName)" $false
    }
}
foreach ($n in 'ui_card_any', 'ui_joker_mask', 'ui_sign_discard', 'ui_sign_hand_card', 'ui_winning_mark') {
    New-Entries $art "$tex\Cards\$n.png" "art/cards/marks/$n.png" "mark $n" $false
}
# UI
foreach ($f in Get-ChildItem (Join-Path $LegacyAssets "$tex\UI") -File -Filter *.png | Sort-Object Name) {
    New-Entries $art "$tex\UI\$($f.Name)" "art/ui/$($f.Name)" "ui $($f.BaseName)" $true
}
foreach ($n in 'ui_bg_mainmenu', 'ui_lobby_bg', 'ui_game_room_bg') {
    # One legacy .jpg is really a PNG; Godot rejects a mismatched extension, so the target extension follows the magic bytes.
    $head = [IO.File]::ReadAllBytes((Join-Path $LegacyAssets "$tex\UI\$n.jpg"))[0..1]
    $ext = if ($head[0] -eq 0x89 -and $head[1] -eq 0x50) { 'png' } else { 'jpg' }
    New-Entries $art "$tex\UI\$n.jpg" "art/ui/$n.$ext" "background $n" $false
}
New-Entries $art "$tex\icon.png" 'art/ui/icon.png' 'app icon' $false
# avatars
foreach ($i in 1..18) {
    $n = 'avatar{0:D2}.png' -f $i
    New-Entries $art "$tex\UI\avatar\$n" "art/avatars/$n" "avatar $i" $false
}
# skills
foreach ($f in Get-ChildItem (Join-Path $LegacyAssets "$tex\UI\Skill") -File -Filter *.png | Sort-Object Name) {
    New-Entries $art "$tex\UI\Skill\$($f.Name)" "art/skills/$($f.Name)" "skill $($f.BaseName)" $true
}
Write-Manifest $art (Join-Path $content 'art/manifest.json')

# fonts
$fonts = [System.Collections.Generic.List[object]]::new()
$fontUsage = [ordered]@{
    'ACGN-SetoPopGB-Flash.ttf' = 'title'; 'DFYuanW7-GB2312.ttf' = 'default'
    'Lets-go-Digital.TTF' = 'timer'; 'num.ttf' = 'score'
}
foreach ($k in $fontUsage.Keys) { New-Entries $fonts "Fonts\$k" "fonts/$k" "font $($fontUsage[$k])" $false }
Write-Manifest $fonts (Join-Path $content 'fonts/manifest.json')

# audio
$audio = [System.Collections.Generic.List[object]]::new()
$snd = 'Resources\Sounds'
foreach ($n in 'openning', 'main_menu', 'room') { New-Entries $audio "$snd\$n.mp3" "audio/bgm/$n.mp3" "bgm $n" $false }
foreach ($n in 'button', 'card_down', 'dice', 'discard', 'game_deal', 'select_mahjong') {
    New-Entries $audio "$snd\$n.mp3" "audio/sfx/$n.mp3" "sfx $n" $false
}
foreach ($g in 'Female', 'Male') {
    $gl = $g.ToLowerInvariant()
    foreach ($i in 1..34) { New-Entries $audio "$snd\Mandarin\$g\Mahjong\$i.mp3" "audio/voice/$gl/mahjong/$i.mp3" "voice $gl mahjong $i" $false }
    foreach ($n in 'Kong', 'Pong', 'SelfDrawn') { New-Entries $audio "$snd\Mandarin\$g\Skills\$n.mp3" "audio/voice/$gl/skills/$n.mp3" "voice $gl skill $n" $false }
}
Write-Manifest $audio (Join-Path $content 'audio/manifest.json')

"art=$($art.Count) fonts=$($fonts.Count) audio=$($audio.Count)"
