param(
    [Parameter(Mandatory = $true)][string]$ExecutablePath,
    [Parameter(Mandatory = $true)][string]$VideoUrl,
    [Parameter(Mandatory = $true)][string]$BuildCommit,
    [string]$MultipartVideoUrl,
    [switch]$BaselineHarnessOverlay
)

$ErrorActionPreference = "Stop"
$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
$root = Split-Path -Parent $exe
$resultPath = Join-Path $root "media-acceptance\result.json"
if (Get-Process NovaClip -ErrorAction SilentlyContinue) { throw "REAL_MEDIA_ACCEPTANCE_REQUIRES_APP_CLOSED" }
if (Test-Path -LiteralPath $resultPath) { Remove-Item -LiteralPath $resultPath -Force }
$startInfo = [Diagnostics.ProcessStartInfo]::new($exe)
$startInfo.UseShellExecute = $false
$startInfo.WorkingDirectory = $root
$startInfo.EnvironmentVariables["NOVACLIP_MEDIA_ACCEPTANCE_URL"] = $VideoUrl
$startInfo.EnvironmentVariables["NOVACLIP_MEDIA_ACCEPTANCE_MULTIPART_URL"] = $MultipartVideoUrl
$startInfo.EnvironmentVariables["NOVACLIP_BUILD_COMMIT"] = $BuildCommit
$startInfo.EnvironmentVariables["NOVACLIP_ACCEPTANCE_BASELINE"] = if ($BaselineHarnessOverlay) { "1" } else { "0" }
$startInfo.EnvironmentVariables["NOVACLIP_MEDIA_ACCEPTANCE_FFMPEG"] = (Get-Command ffmpeg.exe -ErrorAction Stop).Source
# The acceptance runner emits only bounded public identity/state evidence. It uses
# real playback, WebView2 observations and the same UI enqueue command; no fixture.
$process = [Diagnostics.Process]::Start($startInfo)
try {
    $deadline = (Get-Date).AddMinutes(6)
    do {
        Start-Sleep -Milliseconds 500
        $process.Refresh()
    } while (-not (Test-Path -LiteralPath $resultPath) -and -not $process.HasExited -and (Get-Date) -lt $deadline)
    if (-not (Test-Path -LiteralPath $resultPath)) {
        $reason = if ($process.HasExited) { "APP_EXITED" } else { "DEADLINE_EXCEEDED" }
        throw ("REAL_MEDIA_ACCEPTANCE_RESULT_MISSING:" + $reason)
    }
    $result = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
    if ($result.buildCommit -ne $BuildCommit) { throw "REAL_MEDIA_ACCEPTANCE_BUILD_MISMATCH" }
    if ($result.status -ne "passed") {
        Write-Host ("Real embedded-browser acceptance: " + $result.status + "; " + $result.resultCode)
        throw ("REAL_MEDIA_ACCEPTANCE_" + $result.status.ToUpperInvariant() + ":" + $result.resultCode)
    }
    if (-not [string]::IsNullOrWhiteSpace($MultipartVideoUrl) -and $result.supplementalStatus -ne "passed") { throw "REAL_MEDIA_ACCEPTANCE_SUPPLEMENTAL_MISSING" }
    $probe = Get-Command ffprobe.exe -ErrorAction Stop
    if ($result.downloadDirectoryRelative -notmatch '^downloads[\\/][0-9a-f]{32}$') { throw "REAL_MEDIA_ACCEPTANCE_OUTPUT_DIRECTORY_INVALID" }
    $outputs = @(Get-ChildItem -LiteralPath (Join-Path (Join-Path $root "media-acceptance") $result.downloadDirectoryRelative) -File |
        Where-Object { $_.Extension -in @(".mp4", ".m4a") -and (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -eq $result.outputSha256 })
    if ($outputs.Count -ne 1) { throw "REAL_MEDIA_ACCEPTANCE_OUTPUT_HASH_MISMATCH" }
    $probeJson = & $probe.Source -v error -show_entries stream=codec_type,codec_name -show_entries format=duration,size -of json $outputs[0].FullName
    if ($LASTEXITCODE -ne 0) { throw "REAL_MEDIA_ACCEPTANCE_FFPROBE_FAILED" }
    $mediaProbe = ($probeJson -join "`n") | ConvertFrom-Json
    $types = @($mediaProbe.streams | ForEach-Object { $_.codec_type })
    if ($result.media.videoTracks -gt 0 -and "video" -notin $types) { throw "REAL_MEDIA_ACCEPTANCE_VIDEO_STREAM_MISSING" }
    if ($result.media.audioTracks -gt 0 -and "audio" -notin $types) { throw "REAL_MEDIA_ACCEPTANCE_AUDIO_STREAM_MISSING" }
    if ($result.media.legacySegments -gt 0 -and "video" -notin $types) { throw "REAL_MEDIA_ACCEPTANCE_DURL_VIDEO_MISSING" }
    if ([double]$mediaProbe.format.duration -le 0) { throw "REAL_MEDIA_ACCEPTANCE_DURATION_INVALID" }
    $mediaProbe | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $root "media-acceptance\output-probe.json") -Encoding utf8
    Write-Host ("Real embedded-browser acceptance passed: " + $result.version + "; " + $result.resultCode)
} finally {
    $shutdownFailed = $false
    if (-not $process.HasExited) {
        $null = $process.CloseMainWindow()
        # Allow the window its normal 45-second shutdown budget.
        if (-not $process.WaitForExit(50000)) {
            $shutdownFailed = $true
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
    $process.Dispose()
    if ($shutdownFailed) { throw "REAL_MEDIA_ACCEPTANCE_APP_SHUTDOWN_NOT_COMPLETED" }
}
