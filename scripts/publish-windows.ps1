param(
    [string]$Configuration = "Release",
    [string]$OutputRoot = "artifacts\windows"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
[xml]$versionProps = Get-Content (Join-Path $repoRoot "version.props") -Raw
$version = [string]$versionProps.Project.PropertyGroup.NovaClipVersion
$runtimeIdentifier = [string]$versionProps.Project.PropertyGroup.NovaClipRuntimeIdentifier
if ([string]::IsNullOrWhiteSpace($version) -or [string]::IsNullOrWhiteSpace($runtimeIdentifier)) { throw "VERSION_PROPS_INVALID" }

$publishRoot = Join-Path $repoRoot ("publish\" + $runtimeIdentifier)
$artifactBase = "NovaClip-" + $version + "-" + $runtimeIdentifier
$artifactRoot = if ([IO.Path]::IsPathRooted($OutputRoot)) { $OutputRoot } else { Join-Path $repoRoot $OutputRoot }
$portableRoot = Join-Path $artifactRoot ($artifactBase + "-portable")
$portableZip = Join-Path $artifactRoot ($artifactBase + "-portable.zip")
$manifestName = "novaclip-package-manifest.json"

New-Item -ItemType Directory -Force -Path $artifactRoot | Out-Null
if (Test-Path -LiteralPath $publishRoot) { Remove-Item -LiteralPath $publishRoot -Recurse -Force }

$appPublishArgs = @("--configuration", $Configuration, "--framework", "net10.0-windows10.0.17763.0", "--runtime", $runtimeIdentifier, "--self-contained", "true", "-p:Platform=x64", "-p:WindowsAppSDKSelfContained=true", "-o", $publishRoot)
dotnet publish (Join-Path $repoRoot "src\NovaClip.App\NovaClip.App.csproj") @appPublishArgs
if ($LASTEXITCODE -ne 0) { throw "APP_PUBLISH_FAILED" }

$updaterRoot = Join-Path ([IO.Path]::GetTempPath()) ("NovaClip-updater-publish-" + [Guid]::NewGuid().ToString("N"))
try {
    dotnet publish (Join-Path $repoRoot "src\NovaClip.Updater\NovaClip.Updater.csproj") --configuration $Configuration --framework net10.0 --runtime $runtimeIdentifier --self-contained true -o $updaterRoot
    if ($LASTEXITCODE -ne 0) { throw "UPDATER_PUBLISH_FAILED" }
    Copy-Item -LiteralPath (Join-Path $updaterRoot "NovaClip.Updater.exe") -Destination $publishRoot
} finally {
    if (Test-Path -LiteralPath $updaterRoot) { Remove-Item -LiteralPath $updaterRoot -Recurse -Force }
}

foreach ($name in @("NovaClip.exe", "resources.pri", "NovaClip.Updater.exe")) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishRoot $name) -PathType Leaf)) { throw "PUBLISH_FILE_MISSING:$name" }
}

if (Test-Path -LiteralPath $portableRoot) { Remove-Item -LiteralPath $portableRoot -Recurse -Force }
Copy-Item -LiteralPath $publishRoot -Destination $portableRoot -Recurse -Force
Set-Content -LiteralPath (Join-Path $portableRoot "portable.marker") -Value "NovaClip portable build" -Encoding utf8

$files = @(
    Get-ChildItem -LiteralPath $portableRoot -File -Recurse -Force |
        Where-Object { $_.Name -ne $manifestName } |
        ForEach-Object {
            $relative = [IO.Path]::GetRelativePath($portableRoot, $_.FullName)
            [ordered]@{
                path = $relative.Replace('\','/')
                size = [int64]$_.Length
                sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }
)
$manifest = [ordered]@{
    schemaVersion = 1
    product = "NovaClip"
    version = $version
    runtimeIdentifier = $runtimeIdentifier
    files = $files
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $portableRoot $manifestName) -Encoding utf8

$pendingZip = $portableZip + "." + [Guid]::NewGuid().ToString("N") + ".tmp"
try {
    [IO.Compression.ZipFile]::CreateFromDirectory($portableRoot, $pendingZip)
    [IO.File]::Move($pendingZip, $portableZip, $true)
} finally {
    if (Test-Path -LiteralPath $pendingZip) { Remove-Item -LiteralPath $pendingZip -Force }
}
Write-Host "Portable package: $portableZip"
