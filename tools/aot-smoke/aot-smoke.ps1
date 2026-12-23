<#
.SYNOPSIS
    Export the Godot client for Windows and smoke-test the exported NativeAOT build.

.DESCRIPTION
    M0.1 T-6 baseline close-out tool (docs/milestones/M0.1/T-6-*.md section 1).

    Steps:
      0. AOT toolchain preflight: dotnet SDK 10.0.401, Windows SDK KitsRoot10 from the
         registry, vswhere MSVC x86/x64 tools, the Godot console executable, the
         4.7.2.stable.mono export templates, and no Godot MCP write-back in project.godot.
      1. Clean <repo>/build/windows.
      2. Godot release export with absolute paths; the export log stays under build/.
      3. Copy <repo>/content (rules.json + tables/) next to the exported executable.
      4. Assert the export is a NativeAOT image (no coreclr.dll, hostfxr.dll,
         GodotSharp.dll) and carries no MCP game helper (the pck is embedded in the exe).
      5. Run Mahjong.exe --smoke three times, 60 s timeout per run by default.
      6. Assert CONTENT OK <64 lowercase hex> (equal to content/manifest.json contentHash),
         TABLES OK and M0.1 SMOKE OK, exit code 0, and stderr either empty or exactly the
         documented two-line engine certificate-store error (case-sensitive whole-text match,
         fixed order); record the time from process start to the CONTENT OK line and print
         the median.
      7. Run Mahjong.exe --autoplay three times, 60 s timeout per run by default. Assert exit
         code 0, the same stderr whitelist, stdout contains AUTOPLAY READY exactly once and the
         whole line "GAME OK rounds=8" exactly once, and stdout never contains LOCAL READY
         (--autoplay must not load the UI). Record launch-to-AUTOPLAY READY and launch-to-GAME OK
         milliseconds; assert startup below 3000 and total below 5000 per run; print
         "AOT AUTOPLAY READY MS run=<n> value=<ms>" and "AOT AUTOPLAY TOTAL MS run=<n> value=<ms>"
         and the two medians.
      8. Run Mahjong.exe as a normal GUI startup three times; wait for the LOCAL READY stdout line
         (60 s timeout), record launch-to-LOCAL READY, then kill the process. Assert the whole
         captured stdout contains exactly one LOCAL READY line and no timeout, and the median is
         below 3000 ms; print "AOT GUI STARTUP MS run=<n> value=<ms>" and its median.
      9. Run Mahjong.exe --replay <fixture> three times; read frameCount from the fixture Trailer
         bytes (never hard-coded), wait for the REPLAY READY and REPLAY SEEK MS stdout lines,
         record launch-to-REPLAY READY, then kill the process (its exit code is not asserted).
         Assert exactly one "REPLAY READY frames=<n>" line with n equal to the Trailer frameCount,
         at least one REPLAY SEEK MS line per run, the median of all seek values below 200 ms,
         launch-to-REPLAY READY below 3000 ms, the same stderr whitelist and no ERROR: line; print
         "AOT REPLAY READY MS run=<n> value=<ms>" and "AOT REPLAY SEEK MS run=<n> value=<ms>"
         plus both medians.
      10. Print the AOT AUTOPLAY OK summary line right after the autoplay step; the last line,
          after the replay step, is AOT SMOKE OK.
      11. On any failure print the export log tail plus the last stdout/stderr and exit 1.

    The script and its markers are ASCII only. Exit code 0 means every assertion passed.

.PARAMETER RepoRoot
    Repository root. Defaults to the grandparent directory of this script.

.PARAMETER GodotExe
    Godot 4.7.2 mono console executable used for the headless export.

.PARAMETER TimeoutSeconds
    Timeout in seconds for one process run: --smoke, --autoplay, GUI startup or --replay.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$GodotExe = 'D:\Program Files\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe',
    [int]$TimeoutSeconds = 60
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
$script:BuildDir = Join-Path $script:RepoRoot 'build'
$script:WindowsDir = Join-Path $script:BuildDir 'windows'
$script:ExePath = Join-Path $script:WindowsDir 'Mahjong.exe'
$script:ClientDir = Join-Path $script:RepoRoot 'src\Mahjong.Client'
$script:ContentDir = Join-Path $script:RepoRoot 'content'
$script:LogPath = Join-Path $script:BuildDir 'aot-smoke.log'
$script:ExportLogPath = Join-Path $script:BuildDir 'aot-smoke-export.log'
$script:SmokeLogPath = Join-Path $script:BuildDir 'aot-smoke-run.log'
$script:AutoplayLogPath = Join-Path $script:BuildDir 'aot-smoke-autoplay.log'
$script:GuiLogPath = Join-Path $script:BuildDir 'aot-smoke-gui.log'
$script:ReplayLogPath = Join-Path $script:BuildDir 'aot-smoke-replay.log'
$script:ReplayFixtureRelative = 'src\Mahjong.Tests\fixtures\replay\20261031.mjr'
$script:ReplayFixturePath = Join-Path $script:RepoRoot $script:ReplayFixtureRelative
$script:AutoplayStartupLimitMs = 3000
$script:AutoplayTotalLimitMs = 5000
$script:GuiStartupLimitMs = 3000
$script:ReplayReadyLimitMs = 3000
$script:ReplaySeekLimitMs = 200
$script:ReplayTrailerSize = 81
$script:PeakMemoryLimitMb = 512
$script:SyncContentScript = Join-Path $script:RepoRoot 'tools\sync-content.ps1'
$script:ExportTimeoutSeconds = 900
$script:RunCount = 3
$script:AsciiNeedle = '_mcp_game_helper'
$script:_lastStdout = ''
$script:_lastStderr = ''

# Godot 4.7.2 exported builds on this host print exactly this two-line engine error while
# loading the Windows certificate store at startup. It is unrelated to content, AOT and the
# smoke markers. The whole stderr text must match this anchored, case-sensitive pattern
# (exactly two lines in this order, trailing CRLF included); any other byte fails the run.
$script:EngineStderrPattern = '^ERROR: Failed to read the root certificate store\.\r\n   at: get_system_ca_certificates \(platform/windows/os_windows\.cpp:[0-9]+\)\r\n\z'

New-Item -ItemType Directory -Path $script:BuildDir -Force | Out-Null
Set-Content -LiteralPath $script:LogPath -Value ('aot-smoke log ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding utf8

function Write-Log {
    param([string]$Message)

    $line = '[aot-smoke] ' + $Message
    Add-Content -LiteralPath $script:LogPath -Value $line -Encoding utf8
    Write-Host $line
}

function Stop-Smoke {
    param([string]$Message)

    Write-Log ('FAIL: ' + $Message)

    if (Test-Path -LiteralPath $script:ExportLogPath) {
        Write-Log 'export log tail (40 lines):'
        foreach ($line in @(Get-Content -LiteralPath $script:ExportLogPath -Tail 40 -Encoding utf8)) {
            Write-Log ('  export | ' + $line)
        }
    }

    if ($script:_lastStdout.Length -gt 0) {
        Write-Log 'last stdout:'
        foreach ($line in ($script:_lastStdout -split "`n")) {
            Write-Log ('  stdout | ' + $line)
        }
    }

    if ($script:_lastStderr.Length -gt 0) {
        Write-Log 'last stderr:'
        foreach ($line in ($script:_lastStderr -split "`n")) {
            Write-Log ('  stderr | ' + $line)
        }
    }

    exit 1
}

function Test-FileContainsAscii {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Needle
    )

    # Latin1 maps every byte to one char, so IndexOf finds an ASCII byte sequence.
    $encoding = [System.Text.Encoding]::Latin1
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $chunkSize = 4MB
        $buffer = New-Object byte[] ($chunkSize + $Needle.Length)
        $carry = 0
        while (($read = $stream.Read($buffer, $carry, $chunkSize)) -gt 0) {
            $total = $carry + $read
            $text = $encoding.GetString($buffer, 0, $total)
            if ($text.IndexOf($Needle, [System.StringComparison]::Ordinal) -ge 0) {
                return $true
            }

            $carry = [Math]::Min($Needle.Length - 1, $total)
            if ($carry -gt 0) {
                [System.Array]::Copy($buffer, $total - $carry, $buffer, 0, $carry)
            }
        }
    }
    finally {
        $stream.Dispose()
    }

    return $false
}

function New-GodotProcessStartInfo {
    param(
        [string]$FileName,
        [string[]]$Arguments,
        [string]$WorkingDirectory
    )

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $FileName
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = $WorkingDirectory
    foreach ($argument in $Arguments) {
        [void]$psi.ArgumentList.Add($argument)
    }

    return $psi
}

function Invoke-AutoplayRun {
    param(
        [int]$Run,
        [string]$ExePath,
        [string]$WorkingDirectory,
        [string]$LogFilePath,
        [int]$TimeoutSeconds,
        [string]$StderrPattern,
        [int]$StartupLimitMs,
        [int]$TotalLimitMs,
        [int]$PeakMemoryLimitMb
    )

    # --log-file keeps the engine log out of the user:// profile shared with an open editor.
    $psi = New-GodotProcessStartInfo -FileName $ExePath -WorkingDirectory $WorkingDirectory -Arguments @(
        '--log-file', $LogFilePath,
        '--autoplay'
    )
    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $process = [System.Diagnostics.Process]::Start($psi)
    $stderrTask = $process.StandardError.ReadToEndAsync()
    $lines = New-Object 'System.Collections.Generic.List[string]'
    $readyMs = -1
    $totalMs = -1
    $peakBytes = 0L
    $timedOut = $false

    try {
        $lineTask = $process.StandardOutput.ReadLineAsync()
        while ($true) {
            try {
                if (-not $process.HasExited) {
                    $process.Refresh()
                    if ($process.PeakWorkingSet64 -gt $peakBytes) {
                        $peakBytes = $process.PeakWorkingSet64
                    }
                }
            }
            catch {
            }

            $remaining = ($TimeoutSeconds * 1000) - [int]$stopwatch.ElapsedMilliseconds
            if ($remaining -le 0) {
                $timedOut = $true
                break
            }

            $finished = $lineTask.Wait($remaining)
            if (-not $finished) {
                $timedOut = $true
                break
            }

            $line = $lineTask.Result
            if ($null -eq $line) {
                break
            }

            $lines.Add($line)
            if ($readyMs -lt 0 -and $line -ceq 'AUTOPLAY READY') {
                $readyMs = [int]$stopwatch.ElapsedMilliseconds
            }

            if ($totalMs -lt 0 -and $line -cmatch '^GAME OK rounds=8$') {
                $totalMs = [int]$stopwatch.ElapsedMilliseconds
            }

            $lineTask = $process.StandardOutput.ReadLineAsync()
        }
    }
    finally {
        try {
            if (-not $process.HasExited) {
                $process.Refresh()
                if ($process.PeakWorkingSet64 -gt $peakBytes) {
                    $peakBytes = $process.PeakWorkingSet64
                }
            }
        }
        catch {
        }

        if ($timedOut) {
            try {
                $process.Kill($true)
            }
            catch {
            }
        }
    }

    [void]$process.WaitForExit(5000)
    $invariant = [System.Globalization.CultureInfo]::InvariantCulture
    $peakMb = [Math]::Round(([double]$peakBytes / 1MB), 1)
    $stdoutText = ($lines -join "`n")
    $stderrText = ''
    try {
        $stderrText = $stderrTask.GetAwaiter().GetResult()
    }
    catch {
        $stderrText = ''
    }

    $script:_lastStdout = $stdoutText
    $script:_lastStderr = $stderrText
    $exitCode = -1
    if ($process.HasExited) {
        $exitCode = $process.ExitCode
    }

    Write-Log ('autoplay run ' + $Run + ': exit=' + $exitCode + ' timedOut=' + $timedOut + ' readyMs=' + $readyMs + ' totalMs=' + $totalMs + ' stdoutLines=' + $lines.Count + ' stderrBytes=' + $stderrText.Length)
    foreach ($stdoutLine in $lines) {
        Write-Log ('  stdout | ' + $stdoutLine)
    }

    foreach ($stderrLine in ($stderrText -split "`r?`n")) {
        if ($stderrLine.Length -gt 0) {
            Write-Log ('  stderr | ' + $stderrLine)
        }
    }

    if ($timedOut) {
        Stop-Smoke ('autoplay run ' + $Run + ' timed out after ' + $TimeoutSeconds + ' s')
    }

    if ($exitCode -ne 0) {
        Stop-Smoke ('autoplay run ' + $Run + ' exited with code ' + $exitCode)
    }

    if ($stderrText.Length -gt 0) {
        if (-not ($stderrText -cmatch $StderrPattern)) {
            Stop-Smoke ('autoplay run ' + $Run + ' wrote ' + $stderrText.Length + ' stderr byte(s) that are not exactly the documented two-line certificate-store error')
        }

        Write-Log ('engine-stderr: matched the documented two-line certificate-store error exactly (' + $stderrText.Length + ' byte(s))')
    }

    if ($readyMs -lt 0) {
        Stop-Smoke ('autoplay run ' + $Run + ' never printed AUTOPLAY READY')
    }

    if ($totalMs -lt 0) {
        Stop-Smoke ('autoplay run ' + $Run + ' never printed the whole line "GAME OK rounds=8"')
    }

    $readyCount = @($lines | Where-Object { $_ -ceq 'AUTOPLAY READY' }).Count
    if ($readyCount -ne 1) {
        Stop-Smoke ('autoplay run ' + $Run + ' printed AUTOPLAY READY ' + $readyCount + ' time(s), expected exactly 1')
    }

    $gameOkCount = @($lines | Where-Object { $_ -cmatch '^GAME OK rounds=8$' }).Count
    if ($gameOkCount -ne 1) {
        Stop-Smoke ('autoplay run ' + $Run + ' printed "GAME OK rounds=8" ' + $gameOkCount + ' time(s), expected exactly 1')
    }

    $localReadyCount = @($lines | Where-Object { $_ -ceq 'LOCAL READY' }).Count
    if ($localReadyCount -ne 0) {
        Stop-Smoke ('autoplay run ' + $Run + ' printed LOCAL READY; --autoplay must skip the UI')
    }

    if ($readyMs -ge $StartupLimitMs) {
        Stop-Smoke ('autoplay run ' + $Run + ' startup ' + $readyMs + ' ms is not below ' + $StartupLimitMs + ' ms')
    }

    if ($totalMs -ge $TotalLimitMs) {
        Stop-Smoke ('autoplay run ' + $Run + ' total ' + $totalMs + ' ms is not below ' + $TotalLimitMs + ' ms')
    }

    if ($peakMb -gt $PeakMemoryLimitMb) {
        Stop-Smoke ('autoplay run ' + $Run + ' peak memory ' + $peakMb.ToString('F1', $invariant) + ' MB exceeds ' + $PeakMemoryLimitMb + ' MB')
    }

    Write-Log ('AOT AUTOPLAY READY MS run=' + $Run + ' value=' + $readyMs)
    Write-Log ('AOT AUTOPLAY TOTAL MS run=' + $Run + ' value=' + $totalMs)
    Write-Log ('AOT AUTOPLAY PEAK MEMORY MB run=' + $Run + ' value=' + $peakMb.ToString('F1', $invariant))
    return @{ ReadyMs = $readyMs; TotalMs = $totalMs; PeakMb = $peakMb }
}

function Invoke-GuiStartupRun {
    param(
        [int]$Run,
        [string]$ExePath,
        [string]$WorkingDirectory,
        [string]$LogFilePath,
        [int]$TimeoutSeconds,
        [string]$StderrPattern,
        [int]$PeakMemoryLimitMb
    )

    # Pass --local so GUI startup bypasses the main menu and enters LocalGame.tscn directly,
    # verifying real single-player session creation, TableViewProjection, and first Table.Render -> LOCAL READY.
    $psi = New-GodotProcessStartInfo -FileName $ExePath -WorkingDirectory $WorkingDirectory -Arguments @(
        '--local', '--log-file', $LogFilePath
    )
    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $process = [System.Diagnostics.Process]::Start($psi)
    $stderrTask = $process.StandardError.ReadToEndAsync()
    $lines = New-Object 'System.Collections.Generic.List[string]'
    $readyMs = -1
    $peakBytes = 0L
    $timedOut = $false

    try {
        $lineTask = $process.StandardOutput.ReadLineAsync()
        while ($true) {
            try {
                if (-not $process.HasExited) {
                    $process.Refresh()
                    if ($process.PeakWorkingSet64 -gt $peakBytes) {
                        $peakBytes = $process.PeakWorkingSet64
                    }
                }
            }
            catch {
            }

            $remaining = ($TimeoutSeconds * 1000) - [int]$stopwatch.ElapsedMilliseconds
            if ($remaining -le 0) {
                $timedOut = $true
                break
            }

            $finished = $lineTask.Wait($remaining)
            if (-not $finished) {
                $timedOut = $true
                break
            }

            $line = $lineTask.Result
            if ($null -eq $line) {
                break
            }

            $lines.Add($line)
            if ($line -ceq 'LOCAL READY') {
                $readyMs = [int]$stopwatch.ElapsedMilliseconds
                break
            }

            $lineTask = $process.StandardOutput.ReadLineAsync()
        }
    }
    finally {
        try {
            if (-not $process.HasExited) {
                $process.Refresh()
                if ($process.PeakWorkingSet64 -gt $peakBytes) {
                    $peakBytes = $process.PeakWorkingSet64
                }
            }
        }
        catch {
        }

        if (-not $process.HasExited) {
            try {
                $process.Kill($true)
            }
            catch {
            }
        }
    }

    [void]$process.WaitForExit(5000)
    $invariant = [System.Globalization.CultureInfo]::InvariantCulture
    $peakMb = [Math]::Round(([double]$peakBytes / 1MB), 1)

    # Collect stdout still buffered after the kill so the whole-text uniqueness check sees it.
    $tail = ''
    try {
        $tail = $process.StandardOutput.ReadToEnd()
    }
    catch {
        $tail = ''
    }

    foreach ($tailLine in ($tail -split "`r?`n")) {
        if ($tailLine.Length -gt 0) {
            $lines.Add($tailLine)
        }
    }

    $stdoutText = ($lines -join "`n")
    $stderrText = ''
    try {
        $stderrText = $stderrTask.GetAwaiter().GetResult()
    }
    catch {
        $stderrText = ''
    }

    $script:_lastStdout = $stdoutText
    $script:_lastStderr = $stderrText
    $exitCode = -1
    if ($process.HasExited) {
        $exitCode = $process.ExitCode
    }

    Write-Log ('gui run ' + $Run + ': exit=' + $exitCode + ' timedOut=' + $timedOut + ' localReadyMs=' + $readyMs + ' stdoutLines=' + $lines.Count + ' stderrBytes=' + $stderrText.Length)
    foreach ($stdoutLine in $lines) {
        Write-Log ('  stdout | ' + $stdoutLine)
    }

    foreach ($stderrLine in ($stderrText -split "`r?`n")) {
        if ($stderrLine.Length -gt 0) {
            Write-Log ('  stderr | ' + $stderrLine)
        }
    }

    if ($timedOut) {
        Stop-Smoke ('gui run ' + $Run + ' timed out after ' + $TimeoutSeconds + ' s waiting for LOCAL READY')
    }

    if ($stderrText.Length -gt 0) {
        if (-not ($stderrText -cmatch $StderrPattern)) {
            Stop-Smoke ('gui run ' + $Run + ' wrote ' + $stderrText.Length + ' stderr byte(s) that are not exactly the documented two-line certificate-store error')
        }

        Write-Log ('engine-stderr: matched the documented two-line certificate-store error exactly (' + $stderrText.Length + ' byte(s))')
    }

    $guiErrorLines = @($lines | Where-Object { $_.Contains('ERROR:') })
    if ($guiErrorLines.Count -gt 0) {
        Stop-Smoke ('gui run ' + $Run + ' printed ' + $guiErrorLines.Count + ' ERROR: line(s); first: ' + $guiErrorLines[0])
    }

    if ($readyMs -lt 0) {
        Stop-Smoke ('gui run ' + $Run + ' never printed LOCAL READY (exit=' + $exitCode + ')')
    }

    $localReadyCount = @($lines | Where-Object { $_ -ceq 'LOCAL READY' }).Count
    if ($localReadyCount -ne 1) {
        Stop-Smoke ('gui run ' + $Run + ' printed LOCAL READY ' + $localReadyCount + ' time(s), expected exactly 1')
    }

    if ($peakMb -gt $PeakMemoryLimitMb) {
        Stop-Smoke ('gui run ' + $Run + ' peak memory ' + $peakMb.ToString('F1', $invariant) + ' MB exceeds ' + $PeakMemoryLimitMb + ' MB')
    }

    Write-Log ('AOT GUI STARTUP MS run=' + $Run + ' value=' + $readyMs)
    Write-Log ('AOT GUI PEAK MEMORY MB run=' + $Run + ' value=' + $peakMb.ToString('F1', $invariant))
    return @{ ReadyMs = $readyMs; PeakMb = $peakMb }
}

function Get-ReplayFixtureFrameCount {
    param([string]$Path)

    # The Trailer is the fixed 81-byte block at the end of the file: indexOffset u64,
    # indexLength u32, frameCount u32, finalStateHash 32B, flags u8, sha256Body 32B.
    # The frame count is read from those bytes and never hard-coded.
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        Stop-Smoke ('replay fixture not found: ' + $Path)
    }

    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -le $script:ReplayTrailerSize) {
        Stop-Smoke ('replay fixture is too short for an 81-byte Trailer: ' + $Path + ' (' + $bytes.Length + ' byte(s))')
    }

    if (-not ($bytes[0] -eq 0x4D -and $bytes[1] -eq 0x4A -and $bytes[2] -eq 0x52 -and $bytes[3] -eq 0x31)) {
        Stop-Smoke ('replay fixture does not start with the MJR1 magic: ' + $Path)
    }

    $trailerStart = $bytes.Length - $script:ReplayTrailerSize

    # The file format is little-endian and so is this host, so BitConverter reads the fields directly.
    $indexOffset = [System.BitConverter]::ToUInt64($bytes, $trailerStart)
    $indexLength = [System.BitConverter]::ToUInt32($bytes, $trailerStart + 8)
    $frameCount = [System.BitConverter]::ToUInt32($bytes, $trailerStart + 12)

    if (($indexOffset + [uint64]$indexLength + [uint64]$script:ReplayTrailerSize) -ne [uint64]$bytes.Length) {
        Stop-Smoke ('replay fixture Trailer does not describe this file: indexOffset ' + $indexOffset + ' + indexLength ' + $indexLength + ' + 81 != ' + $bytes.Length + ' byte(s)')
    }

    if ($frameCount -eq 0) {
        Stop-Smoke ('replay fixture Trailer frameCount is 0: ' + $Path)
    }

    Write-Log ('replay fixture: ' + $Path + ' (' + $bytes.Length + ' byte(s), Trailer frameCount=' + $frameCount + ')')
    return [int]$frameCount
}

function Invoke-ReplayRun {
    param(
        [int]$Run,
        [string]$ExePath,
        [string]$WorkingDirectory,
        [string]$LogFilePath,
        [string]$FixturePath,
        [int]$TimeoutSeconds,
        [string]$StderrPattern,
        [int]$ExpectedFrameCount,
        [int]$StartupLimitMs
    )

    # --replay is an interactive mode: the script waits for the readiness and seek markers, then ends
    # the process without asserting its exit code, exactly like the GUI startup step.
    $psi = New-GodotProcessStartInfo -FileName $ExePath -WorkingDirectory $WorkingDirectory -Arguments @(
        '--log-file', $LogFilePath,
        '--replay', $FixturePath
    )
    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $process = [System.Diagnostics.Process]::Start($psi)
    $stderrTask = $process.StandardError.ReadToEndAsync()
    $lines = New-Object 'System.Collections.Generic.List[string]'
    $seekValues = New-Object 'System.Collections.Generic.List[double]'
    $readyMs = -1
    $timedOut = $false
    $readyPattern = '^REPLAY READY frames=([0-9]+)$'
    $seekPattern = '^REPLAY SEEK MS from=[0-9]+ to=[0-9]+ value=([0-9]+(\.[0-9]+)?)$'
    $invariant = [System.Globalization.CultureInfo]::InvariantCulture

    try {
        $lineTask = $process.StandardOutput.ReadLineAsync()
        while ($true) {
            $remaining = ($TimeoutSeconds * 1000) - [int]$stopwatch.ElapsedMilliseconds
            if ($remaining -le 0) {
                $timedOut = $true
                break
            }

            $finished = $lineTask.Wait($remaining)
            if (-not $finished) {
                $timedOut = $true
                break
            }

            $line = $lineTask.Result
            if ($null -eq $line) {
                break
            }

            $lines.Add($line)
            if ($readyMs -lt 0 -and $line -cmatch $readyPattern) {
                $readyMs = [int]$stopwatch.ElapsedMilliseconds
            }

            if ($line -cmatch $seekPattern) {
                $seekValues.Add([double]::Parse($Matches[1], $invariant))
            }

            if ($readyMs -ge 0 -and $seekValues.Count -gt 0) {
                break
            }

            $lineTask = $process.StandardOutput.ReadLineAsync()
        }
    }
    finally {
        if (-not $process.HasExited) {
            try {
                $process.Kill($true)
            }
            catch {
            }
        }
    }

    [void]$process.WaitForExit(5000)

    # Collect stdout still buffered after the kill so the whole-text checks see every line.
    $tail = ''
    try {
        $tail = $process.StandardOutput.ReadToEnd()
    }
    catch {
        $tail = ''
    }

    foreach ($tailLine in ($tail -split "`r?`n")) {
        if ($tailLine.Length -gt 0) {
            $lines.Add($tailLine)
            if ($tailLine -cmatch $seekPattern) {
                $seekValues.Add([double]::Parse($Matches[1], $invariant))
            }
        }
    }

    $stdoutText = ($lines -join "`n")
    $stderrText = ''
    try {
        $stderrText = $stderrTask.GetAwaiter().GetResult()
    }
    catch {
        $stderrText = ''
    }

    $script:_lastStdout = $stdoutText
    $script:_lastStderr = $stderrText
    $exitCode = -1
    if ($process.HasExited) {
        $exitCode = $process.ExitCode
    }

    $readyLines = @($lines | Where-Object { $_ -cmatch $readyPattern })
    $readyFrames = -1
    if ($readyLines.Count -eq 1) {
        [void]($readyLines[0] -cmatch $readyPattern)
        $readyFrames = [int]$Matches[1]
    }

    $seekMedian = 0.0
    if ($seekValues.Count -gt 0) {
        $sortedSeek = @($seekValues | Sort-Object)
        $seekMedian = [double]$sortedSeek[[int][Math]::Floor($sortedSeek.Count / 2)]
    }

    Write-Log ('replay run ' + $Run + ': exit=' + $exitCode + ' timedOut=' + $timedOut + ' readyMs=' + $readyMs + ' readyLines=' + $readyLines.Count + ' readyFrames=' + $readyFrames + ' seekLines=' + $seekValues.Count + ' stdoutLines=' + $lines.Count + ' stderrBytes=' + $stderrText.Length)
    foreach ($stdoutLine in $lines) {
        Write-Log ('  stdout | ' + $stdoutLine)
    }

    foreach ($stderrLine in ($stderrText -split "`r?`n")) {
        if ($stderrLine.Length -gt 0) {
            Write-Log ('  stderr | ' + $stderrLine)
        }
    }

    if ($timedOut) {
        Stop-Smoke ('replay run ' + $Run + ' timed out after ' + $TimeoutSeconds + ' s waiting for REPLAY READY and REPLAY SEEK MS')
    }

    if ($stderrText.Length -gt 0) {
        if (-not ($stderrText -cmatch $StderrPattern)) {
            Stop-Smoke ('replay run ' + $Run + ' wrote ' + $stderrText.Length + ' stderr byte(s) that are not exactly the documented two-line certificate-store error')
        }

        Write-Log ('engine-stderr: matched the documented two-line certificate-store error exactly (' + $stderrText.Length + ' byte(s))')
    }

    $errorLines = @($lines | Where-Object { $_.Contains('ERROR:') })
    if ($errorLines.Count -gt 0) {
        Stop-Smoke ('replay run ' + $Run + ' printed ' + $errorLines.Count + ' ERROR: line(s); first: ' + $errorLines[0])
    }

    if ($readyLines.Count -ne 1) {
        Stop-Smoke ('replay run ' + $Run + ' printed "REPLAY READY frames=<n>" ' + $readyLines.Count + ' time(s), expected exactly 1')
    }

    if ($readyFrames -ne $ExpectedFrameCount) {
        Stop-Smoke ('replay run ' + $Run + ' reports frames=' + $readyFrames + ' but the fixture Trailer frameCount is ' + $ExpectedFrameCount)
    }

    if ($seekValues.Count -lt 1) {
        Stop-Smoke ('replay run ' + $Run + ' printed no REPLAY SEEK MS line')
    }

    if ($readyMs -lt 0) {
        Stop-Smoke ('replay run ' + $Run + ' never printed REPLAY READY')
    }

    if ($readyMs -ge $StartupLimitMs) {
        Stop-Smoke ('replay run ' + $Run + ' launch-to-READY ' + $readyMs + ' ms is not below ' + $StartupLimitMs + ' ms')
    }

    Write-Log ('AOT REPLAY READY MS run=' + $Run + ' value=' + $readyMs)
    Write-Log ('AOT REPLAY SEEK MS run=' + $Run + ' value=' + $seekMedian.ToString('F3', $invariant))
    return @{ ReadyMs = $readyMs; SeekMedian = $seekMedian; SeekValues = $seekValues }
}

Write-Log ('repo root: ' + $script:RepoRoot)
Write-Log ('godot exe: ' + $GodotExe)

# ---------------------------------------------------------------- step 0
Write-Log 'step 0: AOT toolchain preflight'
$missing = New-Object 'System.Collections.Generic.List[string]'

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnet) {
    $missing.Add('dotnet CLI is not on PATH')
}
else {
    $sdkLines = @(& dotnet --list-sdks)
    $sdkLine = ($sdkLines | Where-Object { $_ -match '^\s*10\.0\.401\s+\[' } | Select-Object -First 1)
    if ($null -eq $sdkLine) {
        $missing.Add('dotnet --list-sdks does not list 10.0.401 (global.json requires it)')
    }
    else {
        Write-Log ('dotnet SDK: ' + $sdkLine.Trim())
    }
}

$kitsRoot10 = $null
try {
    $kitsRoot10 = [string](Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' -ErrorAction Stop).KitsRoot10
}
catch {
    $missing.Add('registry HKLM\SOFTWARE\Microsoft\Windows Kits\Installed Roots does not expose KitsRoot10')
}

if (-not [string]::IsNullOrWhiteSpace($kitsRoot10)) {
    Write-Log ('Windows Kits KitsRoot10: ' + $kitsRoot10)
    $sdkIncludeDir = Join-Path $kitsRoot10 'Include'
    if (-not (Test-Path -LiteralPath $sdkIncludeDir -PathType Container)) {
        $missing.Add('Windows SDK Include directory missing under KitsRoot10: ' + $sdkIncludeDir)
    }
    else {
        $sdkVersions = @(Get-ChildItem -LiteralPath $sdkIncludeDir -Directory | Select-Object -ExpandProperty Name)
        Write-Log ('Windows SDK versions: ' + ($sdkVersions -join ', '))
    }
}

$programFilesX86 = [System.Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
if ([string]::IsNullOrWhiteSpace($programFilesX86)) {
    $programFilesX86 = 'C:\Program Files (x86)'
}

$vswhere = Join-Path $programFilesX86 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
    $missing.Add('vswhere.exe not found: ' + $vswhere)
}
else {
    $vsPathLines = @(& $vswhere -latest -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
    $vsPath = ($vsPathLines -join "`n").Trim()
    if ($vsPath.Length -eq 0) {
        $missing.Add('vswhere found no Visual Studio with Microsoft.VisualStudio.Component.VC.Tools.x86.x64')
    }
    else {
        Write-Log ('vswhere MSVC x86/x64 tools: ' + $vsPath)
        $msvcRoot = Join-Path $vsPath 'VC\Tools\MSVC'
        if (Test-Path -LiteralPath $msvcRoot -PathType Container) {
            $msvcVersions = @(Get-ChildItem -LiteralPath $msvcRoot -Directory | Select-Object -ExpandProperty Name)
            Write-Log ('MSVC toolset versions: ' + ($msvcVersions -join ', '))
        }
    }
}

if (-not (Test-Path -LiteralPath $GodotExe -PathType Leaf)) {
    $missing.Add('Godot console executable not found: ' + $GodotExe)
}
else {
    Write-Log 'Godot console executable: found'
}

$appData = [System.Environment]::GetEnvironmentVariable('APPDATA')
if ([string]::IsNullOrWhiteSpace($appData)) {
    $missing.Add('APPDATA is not set; cannot locate the Godot export templates')
}
else {
    $templateDir = Join-Path $appData 'Godot\export_templates\4.7.2.stable.mono'
    if (-not (Test-Path -LiteralPath $templateDir -PathType Container)) {
        $missing.Add('Godot export template directory not found: ' + $templateDir)
    }
    else {
        Write-Log ('Godot export templates: ' + $templateDir)
        $templateExe = Join-Path $templateDir 'windows_release_x86_64.exe'
        if (-not (Test-Path -LiteralPath $templateExe -PathType Leaf)) {
            $missing.Add('release template not found: ' + $templateExe)
        }
    }
}

$projectGodotPath = Join-Path $script:ClientDir 'project.godot'
if (-not (Test-Path -LiteralPath $projectGodotPath -PathType Leaf)) {
    $missing.Add('project.godot not found: ' + $projectGodotPath)
}
else {
    $projectGodot = Get-Content -LiteralPath $projectGodotPath -Raw -Encoding utf8
    if ($projectGodot -match '_mcp_game_helper' -or $projectGodot -match '(?m)^\[editor_plugins\]') {
        $missing.Add('project.godot carries Godot MCP entries (autoload/_mcp_game_helper or [editor_plugins]); run: git -C <repo> checkout -- src/Mahjong.Client/project.godot src/Mahjong.Client/Startup.tscn')
    }
    else {
        Write-Log 'project.godot: no MCP autoload or editor plugin entry'
    }

    if ($projectGodot -notmatch 'project/solution_directory') {
        $missing.Add('project.godot is missing dotnet/project/solution_directory, so the Godot .NET export cannot find Mahjong.sln')
    }
}

if ($missing.Count -gt 0) {
    foreach ($item in $missing) {
        Write-Log ('MISSING: ' + $item)
    }

    Write-Log 'preflight failed; the AOT export was not attempted'
    exit 1
}

Write-Log 'preflight OK'

# ---------------------------------------------------------------- step 1
Write-Log 'step 1: clean build/windows'
if (Test-Path -LiteralPath $script:WindowsDir) {
    Remove-Item -LiteralPath $script:WindowsDir -Recurse -Force
}

New-Item -ItemType Directory -Path $script:WindowsDir -Force | Out-Null
Write-Log ('clean target: ' + $script:WindowsDir)

# ---------------------------------------------------------------- step 2
Write-Log 'step 2: sync content into src/Mahjong.Client/content and godot release export'
if (-not (Test-Path -LiteralPath $script:SyncContentScript -PathType Leaf)) {
    Stop-Smoke ('sync-content script not found: ' + $script:SyncContentScript)
}

$syncOutput = & pwsh -NoProfile -File $script:SyncContentScript -RepoRoot $script:RepoRoot 2>&1
if ($LASTEXITCODE -ne 0) {
    Stop-Smoke ('sync-content.ps1 exited with code ' + $LASTEXITCODE + ': ' + ($syncOutput -join ' '))
}

Write-Log ('sync-content OK: ' + ($syncOutput -join ' '))
$exportPsi = New-GodotProcessStartInfo -FileName $GodotExe -WorkingDirectory $script:RepoRoot -Arguments @(
    '--headless',
    '--path', $script:ClientDir,
    '--export-release', 'Windows Desktop',
    $script:ExePath
)
$exportProcess = [System.Diagnostics.Process]::Start($exportPsi)
$exportOutTask = $exportProcess.StandardOutput.ReadToEndAsync()
$exportErrTask = $exportProcess.StandardError.ReadToEndAsync()
if (-not $exportProcess.WaitForExit($script:ExportTimeoutSeconds * 1000)) {
    try {
        $exportProcess.Kill($true)
    }
    catch {
    }

    Stop-Smoke ('godot export timed out after ' + $script:ExportTimeoutSeconds + ' s')
}

$exportOut = $exportOutTask.GetAwaiter().GetResult()
$exportErr = $exportErrTask.GetAwaiter().GetResult()
$exportText = (($exportOut + "`n" + $exportErr).Trim())
Set-Content -LiteralPath $script:ExportLogPath -Value $exportText -Encoding utf8
Write-Log ('export exit code: ' + $exportProcess.ExitCode)
Write-Log ('export log: ' + $script:ExportLogPath)
if ($exportProcess.ExitCode -ne 0) {
    Stop-Smoke ('godot export exited with code ' + $exportProcess.ExitCode)
}

# Godot 4.7.2 headless CLI teardown reads export/android/shutdown_adb_on_exit after savepack completes
# without instantiating EditorSettings; ignore only that benign engine shutdown line.
$benignExportError = 'EditorSettings not instantiated yet when getting setting "export/android/shutdown_adb_on_exit"'
$exportErrors = @(
    $exportText -split "`n" |
    Where-Object { $_ -match 'ERROR:' -and $_ -notmatch [regex]::Escape($benignExportError) }
)
if ($exportErrors.Count -gt 0) {
    Stop-Smoke ('godot export log contains ' + $exportErrors.Count + ' ERROR line(s); first: ' + $exportErrors[0])
}

if (-not (Test-Path -LiteralPath $script:ExePath -PathType Leaf)) {
    Stop-Smoke ('exported executable not found: ' + $script:ExePath)
}

# The data directory is named after dotnet/project/assembly_name (Mahjong.Client), not the exe name.
$dataDirs = @(Get-ChildItem -LiteralPath $script:WindowsDir -Directory -Filter 'data_*_windows_x86_64')
if ($dataDirs.Count -ne 1) {
    Stop-Smoke ('expected exactly one data_*_windows_x86_64 directory under ' + $script:WindowsDir + ', found ' + $dataDirs.Count)
}

$dataDir = $dataDirs[0].FullName
Write-Log ('export data directory: ' + $dataDirs[0].Name)
Write-Log ('exported executable: ' + $script:ExePath)

# ---------------------------------------------------------------- step 3
Write-Log 'step 3: copy content/ next to the exported executable'
$targetContent = Join-Path $script:WindowsDir 'content'
$requiredContent = @(
    (Join-Path $script:ContentDir 'rules.json'),
    (Join-Path $script:ContentDir 'manifest.json')
)
foreach ($required in $requiredContent) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        Stop-Smoke ('required content file missing in the repository: ' + $required)
    }
}

$sourceTables = Join-Path $script:ContentDir 'tables'
$sourceTableCount = @(Get-ChildItem -LiteralPath $sourceTables -Filter '*.bytes' -File -ErrorAction SilentlyContinue).Count
if ($sourceTableCount -eq 0) {
    Stop-Smoke ('no .bytes table files under ' + $sourceTables)
}

New-Item -ItemType Directory -Path $targetContent -Force | Out-Null
Copy-Item -Path (Join-Path $script:ContentDir '*') -Destination $targetContent -Recurse -Force
$targetTableCount = @(Get-ChildItem -LiteralPath (Join-Path $targetContent 'tables') -Filter '*.bytes' -File).Count
if ($targetTableCount -ne $sourceTableCount) {
    Stop-Smoke ('content copy is incomplete: source tables ' + $sourceTableCount + ', copied tables ' + $targetTableCount)
}

if (-not (Test-Path -LiteralPath (Join-Path $targetContent 'rules.json') -PathType Leaf)) {
    Stop-Smoke 'rules.json was not copied into the export'
}

Write-Log ('content copied: rules.json + manifest.json + ' + $targetTableCount + ' table file(s)')

foreach ($assetDirName in @('art', 'fonts', 'audio')) {
    $assetDir = Join-Path $targetContent $assetDirName
    if (-not (Test-Path -LiteralPath $assetDir -PathType Container)) {
        Stop-Smoke ('content asset directory missing in export: ' + $assetDir)
    }

    $assetManifest = Join-Path $assetDir 'manifest.json'
    if (-not (Test-Path -LiteralPath $assetManifest -PathType Leaf)) {
        Stop-Smoke ('content asset manifest missing in export: ' + $assetManifest)
    }

    $assetFileCount = @(Get-ChildItem -LiteralPath $assetDir -Recurse -File | Where-Object { $_.Name -ne 'manifest.json' }).Count
    if ($assetFileCount -eq 0) {
        Stop-Smoke ('content asset directory has no files in export: ' + $assetDir)
    }

    Write-Log ('content asset OK: ' + $assetDirName + '/ (' + $assetFileCount + ' file(s) + manifest.json)')
}

# ---------------------------------------------------------------- step 4
Write-Log 'step 4: assert NativeAOT image and no MCP game helper'
foreach ($forbiddenName in @('coreclr.dll', 'hostfxr.dll', 'GodotSharp.dll')) {
    $hits = @(Get-ChildItem -LiteralPath $dataDir -Recurse -File -Filter $forbiddenName -ErrorAction SilentlyContinue)
    if ($hits.Count -gt 0) {
        Stop-Smoke ('forbidden runtime file in the export data directory: ' + $hits[0].FullName)
    }
}

Write-Log 'no coreclr.dll, hostfxr.dll or GodotSharp.dll in the export data directory'

$scannedFiles = 0
$scannedBytes = 0
foreach ($file in @(Get-ChildItem -LiteralPath $script:WindowsDir -Recurse -File)) {
    if ($file.FullName.StartsWith($targetContent, [System.StringComparison]::OrdinalIgnoreCase)) {
        continue
    }

    if (Test-FileContainsAscii -Path $file.FullName -Needle $script:AsciiNeedle) {
        Stop-Smoke ('exported file contains ' + $script:AsciiNeedle + ': ' + $file.FullName)
    }

    $scannedFiles++
    $scannedBytes += $file.Length
}

Write-Log ('scanned ' + $scannedFiles + ' exported file(s), ' + $scannedBytes + ' bytes: ' + $script:AsciiNeedle + ' not found (the pck is embedded in ' + [System.IO.Path]::GetFileName($script:ExePath) + ')')

# ---------------------------------------------------------------- step 5 / 6
$manifestPath = Join-Path $script:ContentDir 'manifest.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding utf8 | ConvertFrom-Json
$expectedHash = [string]$manifest.contentHash
if ($expectedHash -notmatch '^[0-9a-f]{64}$') {
    Stop-Smoke ('content/manifest.json contentHash is not 64 lowercase hex: ' + $expectedHash)
}

Write-Log ('expected contentHash: ' + $expectedHash)
Write-Log ('step 5: run --smoke ' + $script:RunCount + ' time(s), timeout ' + $TimeoutSeconds + ' s per run')
$timings = New-Object 'System.Collections.Generic.List[int]'

for ($run = 1; $run -le $script:RunCount; $run++) {
    # --log-file keeps the engine log out of the user:// profile shared with an open editor,
    # which would otherwise add file-rotation errors to stderr on this host.
    $psi = New-GodotProcessStartInfo -FileName $script:ExePath -WorkingDirectory $script:WindowsDir -Arguments @(
        '--log-file', $script:SmokeLogPath,
        '--smoke'
    )
    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $process = [System.Diagnostics.Process]::Start($psi)
    $stderrTask = $process.StandardError.ReadToEndAsync()
    $lines = New-Object 'System.Collections.Generic.List[string]'
    $firstContentOkMs = -1
    $timedOut = $false

    try {
        $lineTask = $process.StandardOutput.ReadLineAsync()
        while ($true) {
            $remaining = ($TimeoutSeconds * 1000) - [int]$stopwatch.ElapsedMilliseconds
            if ($remaining -le 0) {
                $timedOut = $true
                break
            }

            $finished = $lineTask.Wait($remaining)
            if (-not $finished) {
                $timedOut = $true
                break
            }

            $line = $lineTask.Result
            if ($null -eq $line) {
                break
            }

            $lines.Add($line)
            if ($firstContentOkMs -lt 0 -and $line.Contains('CONTENT OK ')) {
                $firstContentOkMs = [int]$stopwatch.ElapsedMilliseconds
            }

            $lineTask = $process.StandardOutput.ReadLineAsync()
        }
    }
    finally {
        if ($timedOut) {
            try {
                $process.Kill($true)
            }
            catch {
            }
        }
    }

    [void]$process.WaitForExit(5000)
    $stdoutText = ($lines -join "`n")
    $stderrText = ''
    try {
        $stderrText = $stderrTask.GetAwaiter().GetResult()
    }
    catch {
        $stderrText = ''
    }

    $script:_lastStdout = $stdoutText
    $script:_lastStderr = $stderrText
    $exitCode = -1
    if ($process.HasExited) {
        $exitCode = $process.ExitCode
    }

    Write-Log ('run ' + $run + ': exit=' + $exitCode + ' timedOut=' + $timedOut + ' firstContentOkMs=' + $firstContentOkMs + ' stdoutLines=' + $lines.Count + ' stderrBytes=' + $stderrText.Length)
    foreach ($line in $lines) {
        Write-Log ('  stdout | ' + $line)
    }

    # Log stderr verbatim first, then require the whole text to match the documented pattern.
    foreach ($stderrLine in ($stderrText -split "`r?`n")) {
        if ($stderrLine.Length -gt 0) {
            Write-Log ('  stderr | ' + $stderrLine)
        }
    }

    if ($timedOut) {
        Stop-Smoke ('smoke run ' + $run + ' timed out after ' + $TimeoutSeconds + ' s')
    }

    if ($exitCode -ne 0) {
        Stop-Smoke ('smoke run ' + $run + ' exited with code ' + $exitCode)
    }

    if ($stderrText.Length -gt 0) {
        if (-not ($stderrText -cmatch $script:EngineStderrPattern)) {
            Stop-Smoke ('smoke run ' + $run + ' wrote ' + $stderrText.Length + ' stderr byte(s) that are not exactly the documented two-line certificate-store error')
        }

        Write-Log ('engine-stderr: matched the documented two-line certificate-store error exactly (' + $stderrText.Length + ' byte(s))')
    }

    if ($firstContentOkMs -lt 0) {
        Stop-Smoke ('smoke run ' + $run + ' never printed CONTENT OK')
    }

    if ($stdoutText -notmatch 'CONTENT OK ([0-9a-f]{64})') {
        Stop-Smoke ('smoke run ' + $run + ' has no "CONTENT OK <64 hex>" line')
    }

    $actualHash = $Matches[1]
    if ($actualHash -ne $expectedHash) {
        Stop-Smoke ('contentHash mismatch: manifest ' + $expectedHash + ', exported build ' + $actualHash)
    }

    if (-not $stdoutText.Contains('TABLES OK ')) {
        Stop-Smoke ('smoke run ' + $run + ' did not print the TABLES OK line')
    }

    if (-not $stdoutText.Contains('M0.1 SMOKE OK')) {
        Stop-Smoke ('smoke run ' + $run + ' did not print M0.1 SMOKE OK')
    }

    $timings.Add($firstContentOkMs)
    Write-Log ('AOT STARTUP MS run=' + $run + ' value=' + $firstContentOkMs)
}

$sortedTimings = @($timings | Sort-Object)
$median = $sortedTimings[[int][Math]::Floor($sortedTimings.Count / 2)]
Write-Log ('AOT STARTUP MEDIAN MS value=' + $median)

# ---------------------------------------------------------------- step 7
Write-Log ('step 7: run --autoplay ' + $script:RunCount + ' time(s), timeout ' + $TimeoutSeconds + ' s per run')
$autoplayReadyTimings = New-Object 'System.Collections.Generic.List[int]'
$autoplayTotalTimings = New-Object 'System.Collections.Generic.List[int]'
$autoplayPeakMemory = New-Object 'System.Collections.Generic.List[double]'

for ($run = 1; $run -le $script:RunCount; $run++) {
    $result = Invoke-AutoplayRun -Run $run -ExePath $script:ExePath -WorkingDirectory $script:WindowsDir -LogFilePath $script:AutoplayLogPath -TimeoutSeconds $TimeoutSeconds -StderrPattern $script:EngineStderrPattern -StartupLimitMs $script:AutoplayStartupLimitMs -TotalLimitMs $script:AutoplayTotalLimitMs -PeakMemoryLimitMb $script:PeakMemoryLimitMb
    $autoplayReadyTimings.Add([int]$result.ReadyMs)
    $autoplayTotalTimings.Add([int]$result.TotalMs)
    $autoplayPeakMemory.Add([double]$result.PeakMb)
}

$invariantStep = [System.Globalization.CultureInfo]::InvariantCulture
$sortedAutoplayReady = @($autoplayReadyTimings | Sort-Object)
$autoplayReadyMedian = $sortedAutoplayReady[[int][Math]::Floor($sortedAutoplayReady.Count / 2)]
$sortedAutoplayTotal = @($autoplayTotalTimings | Sort-Object)
$autoplayTotalMedian = $sortedAutoplayTotal[[int][Math]::Floor($sortedAutoplayTotal.Count / 2)]
$sortedAutoplayPeak = @($autoplayPeakMemory | Sort-Object)
$autoplayPeakMax = [double]$sortedAutoplayPeak[$sortedAutoplayPeak.Count - 1]
Write-Log ('AOT AUTOPLAY STARTUP MEDIAN MS value=' + $autoplayReadyMedian)
Write-Log ('AOT AUTOPLAY TOTAL MEDIAN MS value=' + $autoplayTotalMedian)
Write-Log ('AOT AUTOPLAY PEAK MEMORY MAX MB value=' + $autoplayPeakMax.ToString('F1', $invariantStep))
Write-Log 'AOT AUTOPLAY OK'

# ---------------------------------------------------------------- step 8
Write-Log ('step 8: GUI startup ' + $script:RunCount + ' time(s), wait for LOCAL READY, timeout ' + $TimeoutSeconds + ' s per run')
$guiTimings = New-Object 'System.Collections.Generic.List[int]'
$guiPeakMemory = New-Object 'System.Collections.Generic.List[double]'

for ($run = 1; $run -le $script:RunCount; $run++) {
    $result = Invoke-GuiStartupRun -Run $run -ExePath $script:ExePath -WorkingDirectory $script:WindowsDir -LogFilePath $script:GuiLogPath -TimeoutSeconds $TimeoutSeconds -StderrPattern $script:EngineStderrPattern -PeakMemoryLimitMb $script:PeakMemoryLimitMb
    $guiTimings.Add([int]$result.ReadyMs)
    $guiPeakMemory.Add([double]$result.PeakMb)
}

$sortedGui = @($guiTimings | Sort-Object)
$guiMedian = $sortedGui[[int][Math]::Floor($sortedGui.Count / 2)]
$sortedGuiPeak = @($guiPeakMemory | Sort-Object)
$guiPeakMax = [double]$sortedGuiPeak[$sortedGuiPeak.Count - 1]
Write-Log ('AOT GUI STARTUP MEDIAN MS value=' + $guiMedian)
Write-Log ('AOT GUI PEAK MEMORY MAX MB value=' + $guiPeakMax.ToString('F1', $invariantStep))
if ($guiMedian -ge $script:GuiStartupLimitMs) {
    Stop-Smoke ('GUI startup median ' + $guiMedian + ' ms is not below ' + $script:GuiStartupLimitMs + ' ms')
}

# ---------------------------------------------------------------- step 9
Write-Log ('step 9: run --replay ' + $script:ReplayFixtureRelative + ' ' + $script:RunCount + ' time(s), wait for REPLAY READY and REPLAY SEEK MS, timeout ' + $TimeoutSeconds + ' s per run')
# Clear the previous step's output tails so a fixture failure reports only this step.
$script:_lastStdout = ''
$script:_lastStderr = ''
$fixtureFrameCount = Get-ReplayFixtureFrameCount -Path $script:ReplayFixturePath
$replayReadyTimings = New-Object 'System.Collections.Generic.List[int]'
$replaySeekValues = New-Object 'System.Collections.Generic.List[double]'

for ($run = 1; $run -le $script:RunCount; $run++) {
    $result = Invoke-ReplayRun -Run $run -ExePath $script:ExePath -WorkingDirectory $script:WindowsDir -LogFilePath $script:ReplayLogPath -FixturePath $script:ReplayFixturePath -TimeoutSeconds $TimeoutSeconds -StderrPattern $script:EngineStderrPattern -ExpectedFrameCount $fixtureFrameCount -StartupLimitMs $script:ReplayReadyLimitMs
    $replayReadyTimings.Add([int]$result.ReadyMs)
    foreach ($seekValue in $result.SeekValues) {
        $replaySeekValues.Add([double]$seekValue)
    }
}

$invariantCulture = [System.Globalization.CultureInfo]::InvariantCulture
$sortedReplayReady = @($replayReadyTimings | Sort-Object)
$replayReadyMedian = $sortedReplayReady[[int][Math]::Floor($sortedReplayReady.Count / 2)]
$sortedReplaySeek = @($replaySeekValues | Sort-Object)
$replaySeekMedian = [double]$sortedReplaySeek[[int][Math]::Floor($sortedReplaySeek.Count / 2)]
Write-Log ('AOT REPLAY READY MEDIAN MS value=' + $replayReadyMedian)
Write-Log ('AOT REPLAY SEEK MEDIAN MS value=' + $replaySeekMedian.ToString('F3', $invariantCulture))
if ($replayReadyMedian -ge $script:ReplayReadyLimitMs) {
    Stop-Smoke ('replay launch-to-READY median ' + $replayReadyMedian + ' ms is not below ' + $script:ReplayReadyLimitMs + ' ms')
}

if ($replaySeekMedian -ge $script:ReplaySeekLimitMs) {
    Stop-Smoke ('replay seek median ' + $replaySeekMedian.ToString('F3', $invariantCulture) + ' ms is not below ' + $script:ReplaySeekLimitMs + ' ms')
}

Write-Log 'AOT SMOKE OK'
exit 0
