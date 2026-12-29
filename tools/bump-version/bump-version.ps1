param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Target,

    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$SemverPattern = '^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?$'

function Read-Utf8Text {
    param([string]$Path)
    return [System.IO.File]::ReadAllText($Path, $Utf8NoBom)
}

function Write-Utf8Text {
    param(
        [string]$Path,
        [string]$Content
    )
    [System.IO.File]::WriteAllText($Path, $Content, $Utf8NoBom)
}

function Parse-Semver {
    param([string]$Version)
    $m = [regex]::Match($Version, $SemverPattern)
    if (-not $m.Success) {
        throw "Invalid semantic version: '$Version'. Expected X.Y.Z or X.Y.Z-prerelease."
    }

    $major = [int]$m.Groups[1].Value
    $minor = [int]$m.Groups[2].Value
    $patch = [int]$m.Groups[3].Value
    $prerelease = if ($m.Groups[4].Success) { $m.Groups[4].Value } else { $null }

    if ($minor -ge 100 -or $patch -ge 100) {
        throw "minor and patch must be < 100 for versionCode encoding: '$Version'."
    }

    if ($null -eq $prerelease) {
        $preNum = 99
    }
    else {
        $trailing = [regex]::Match($prerelease, '(\d+)$')
        if ($trailing.Success) {
            $preNum = [int]$trailing.Groups[1].Value
            if ($preNum -lt 0 -or $preNum -gt 98) {
                throw "Prerelease numeric suffix must be in 0..98: '$prerelease'."
            }
        }
        else {
            $preNum = 1
        }
    }

    $versionCode = $major * 1000000 + $minor * 10000 + $patch * 100 + $preNum
    return [pscustomobject]@{
        Raw         = $Version
        Major       = $major
        Minor       = $minor
        Patch       = $patch
        Prerelease  = $prerelease
        VersionCode = $versionCode
    }
}

function Replace-Checked {
    param(
        [string]$Text,
        [string]$Pattern,
        [string]$Replacement,
        [string]$Description,
        [int]$MinCount = 1,
        [int]$ExactCount = -1
    )
    $matches = [regex]::Matches($Text, $Pattern)
    $count = $matches.Count
    if ($ExactCount -ge 0 -and $count -ne $ExactCount) {
        throw "Expected exactly $ExactCount match(es) for $Description, found $count."
    }
    if ($count -lt $MinCount) {
        throw "Expected at least $MinCount match(es) for $Description, found $count."
    }
    $updated = [regex]::Replace($Text, $Pattern, $Replacement)
    return [pscustomobject]@{
        Text  = $updated
        Count = $count
    }
}

# Resolve target files relative to repository root.
$PropsPath = Join-Path $RepoRoot "Directory.Build.props"
$GodotProjPath = Join-Path $RepoRoot "src\Mahjong.Client\project.godot"
$ExportPresetsPath = Join-Path $RepoRoot "src\Mahjong.Client\export_presets.cfg"
$StartupPath = Join-Path $RepoRoot "src\Mahjong.Client\Startup.cs"
$HttpTestsPath = Join-Path $RepoRoot "src\Mahjong.Tests\Server\ServerHttpApiTests.cs"

foreach ($required in @($PropsPath, $GodotProjPath, $ExportPresetsPath, $StartupPath, $HttpTestsPath)) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Required file not found: $required"
    }
}

# Read current version from Directory.Build.props.
$propsText = Read-Utf8Text -Path $PropsPath
$propsPattern = '(<Version Condition="''\$\(Version\)'' == ''''">)([^<]+)(</Version>)'
$propsMatch = [regex]::Match($propsText, $propsPattern)
if (-not $propsMatch.Success) {
    throw "Could not locate <Version> element in Directory.Build.props."
}
$currentVersionStr = $propsMatch.Groups[2].Value.Trim()
$current = Parse-Semver -Version $currentVersionStr

# Resolve new version string (explicit semver or patch/minor/major keyword).
switch ($Target.ToLowerInvariant()) {
    "patch" {
        $newVersionStr = "$($current.Major).$($current.Minor).$($current.Patch + 1)"
    }
    "minor" {
        $newVersionStr = "$($current.Major).$($current.Minor + 1).0"
    }
    "major" {
        $newVersionStr = "$($current.Major + 1).0.0"
    }
    default {
        $newVersionStr = $Target.Trim()
    }
}

$next = Parse-Semver -Version $newVersionStr

# Prepare all replacements in memory before touching disk.
$planned = @()

# 1. Directory.Build.props
$rProps = Replace-Checked `
    -Text $propsText `
    -Pattern $propsPattern `
    -Replacement "`${1}$($next.Raw)`${3}" `
    -Description "Directory.Build.props <Version>" `
    -ExactCount 1
$planned += [pscustomobject]@{
    RelPath = "Directory.Build.props"
    FullPath = $PropsPath
    OldText = $propsText
    NewText = $rProps.Text
    Matches = $rProps.Count
}

# 2. src/Mahjong.Client/project.godot
$godotText = Read-Utf8Text -Path $GodotProjPath
$rGodot = Replace-Checked `
    -Text $godotText `
    -Pattern '(?m)^(config/version=")[^"]*("(?=\r?$))' `
    -Replacement "`${1}$($next.Raw)`${2}" `
    -Description "project.godot config/version" `
    -ExactCount 1
$planned += [pscustomobject]@{
    RelPath = "src/Mahjong.Client/project.godot"
    FullPath = $GodotProjPath
    OldText = $godotText
    NewText = $rGodot.Text
    Matches = $rGodot.Count
}

# 3. src/Mahjong.Client/export_presets.cfg
$presetsText = Read-Utf8Text -Path $ExportPresetsPath
$rPresetsName = Replace-Checked `
    -Text $presetsText `
    -Pattern '(?m)^(version/name=")[^"]*("(?=\r?$))' `
    -Replacement "`${1}$($next.Raw)`${2}" `
    -Description "export_presets.cfg version/name" `
    -MinCount 2
$rPresetsCode = Replace-Checked `
    -Text $rPresetsName.Text `
    -Pattern '(?m)^(version/code=)\d+(?=\r?$)' `
    -Replacement "`${1}$($next.VersionCode)" `
    -Description "export_presets.cfg version/code" `
    -MinCount 2
$planned += [pscustomobject]@{
    RelPath = "src/Mahjong.Client/export_presets.cfg"
    FullPath = $ExportPresetsPath
    OldText = $presetsText
    NewText = $rPresetsCode.Text
    Matches = ($rPresetsName.Count + $rPresetsCode.Count)
}

# 4. src/Mahjong.Client/Startup.cs
$startupText = Read-Utf8Text -Path $StartupPath
$rStartup = Replace-Checked `
    -Text $startupText `
    -Pattern '(ProjectSettings\.GetSetting\("application/config/version",\s*")[^"]*("\))' `
    -Replacement "`${1}$($next.Raw)`${2}" `
    -Description "Startup.cs fallback version" `
    -ExactCount 1
$planned += [pscustomobject]@{
    RelPath = "src/Mahjong.Client/Startup.cs"
    FullPath = $StartupPath
    OldText = $startupText
    NewText = $rStartup.Text
    Matches = $rStartup.Count
}

# 5. src/Mahjong.Tests/Server/ServerHttpApiTests.cs
$testsText = Read-Utf8Text -Path $HttpTestsPath
$rTests = Replace-Checked `
    -Text $testsText `
    -Pattern '(Assert\.Equal\(")[^"]*(",\s*health\.Version\);)' `
    -Replacement "`${1}$($next.Raw)`${2}" `
    -Description "ServerHttpApiTests.cs health.Version assertion" `
    -ExactCount 1
$planned += [pscustomobject]@{
    RelPath = "src/Mahjong.Tests/Server/ServerHttpApiTests.cs"
    FullPath = $HttpTestsPath
    OldText = $testsText
    NewText = $rTests.Text
    Matches = $rTests.Count
}

$mode = if ($DryRun) { "DRY-RUN" } else { "APPLY" }
Write-Output "[$mode] Version: $($current.Raw) (code $($current.VersionCode)) -> $($next.Raw) (code $($next.VersionCode))"

foreach ($item in $planned) {
    $changed = $item.OldText -ne $item.NewText
    if (-not $DryRun -and $changed) {
        Write-Utf8Text -Path $item.FullPath -Content $item.NewText
    }
    $state = if (-not $changed) { "unchanged" } elseif ($DryRun) { "would-update" } else { "updated" }
    Write-Output "  - $($item.RelPath): $state (matches=$($item.Matches))"
}

if ($DryRun) {
    Write-Output "Dry run complete. No files were modified."
}
else {
    Write-Output "Version bump complete."
}
