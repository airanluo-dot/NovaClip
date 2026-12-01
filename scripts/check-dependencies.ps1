$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$propsPath = Join-Path $root "Directory.Packages.props"
$props = Get-Content $propsPath -Raw
if ($props -notmatch "<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>") { throw "DEPENDENCY_POLICY_CENTRAL_VERSIONS_REQUIRED" }
$buildProps = Get-Content (Join-Path $root "Directory.Build.props") -Raw
if ($buildProps -notmatch "<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>") { throw "DEPENDENCY_POLICY_LOCKFILE_REQUIRED" }
if ($buildProps -notmatch "<LangVersion>14.0</LangVersion>") { throw "DEPENDENCY_POLICY_LANGUAGE_VERSION_REQUIRED" }
$globalJson = Get-Content (Join-Path $root "global.json") -Raw
if ($globalJson -notmatch '"rollForward"\s*:\s*"disable"') { throw "DEPENDENCY_POLICY_SDK_ROLLFORWARD_REQUIRED" }

$noticePath = Join-Path $root "docs\THIRD_PARTY_NOTICES.md"
if (-not (Test-Path $noticePath)) { throw "DEPENDENCY_POLICY_LICENSE_MANIFEST_MISSING" }
$noticeText = Get-Content $noticePath -Raw
$referenceProject = Join-Path $root "src\NovaClip.Contracts\NovaClip.Contracts.csproj"
$inventory = & dotnet msbuild $referenceProject -nologo -getItem:PackageVersion
if ($LASTEXITCODE -ne 0) { throw "DEPENDENCY_POLICY_VERSION_EVALUATION_FAILED" }
$packages = ($inventory -join "`n" | ConvertFrom-Json).Items.PackageVersion
if (-not $packages) { throw "DEPENDENCY_POLICY_CENTRAL_VERSIONS_REQUIRED" }
foreach ($package in $packages) {
    $packageId = $package.Identity
    $version = $package.Version
    # NuGet also accepts a single exact version enclosed in square brackets.
    if ($version -match '^\[(.+)\]$') { $version = $Matches[1] }
    if ($version -notmatch '^\d+(\.\d+){0,3}(\+[0-9A-Za-z.-]+)?$') {
        throw "DEPENDENCY_POLICY_FLOATING_OR_PREVIEW_VERSION:$packageId=$version"
    }
    if ($noticeText -notmatch ("(?m)^\|\s*" + [regex]::Escape($packageId) + "\s*\|")) {
        throw "DEPENDENCY_POLICY_LICENSE_ENTRY_MISSING:" + $packageId
    }
}
if (-not (Test-Path (Join-Path $root "scripts\write-dependency-sbom.ps1"))) { throw "DEPENDENCY_POLICY_SBOM_SCRIPT_MISSING" }

$projects = Get-ChildItem (Join-Path $root "src"), (Join-Path $root "tests") -Recurse -File -Filter *.csproj
foreach ($project in $projects) {
    [xml]$projectXml = Get-Content $project.FullName -Raw
    if ($projectXml.SelectSingleNode('//PackageReference[@Version or @VersionOverride or Version or VersionOverride]')) {
        throw "DEPENDENCY_POLICY_PROJECT_VERSION_OVERRIDE:" + $project.FullName
    }
}
$workflowFiles = Get-ChildItem (Join-Path $root ".github\workflows") -File -Filter *.yml
foreach ($workflow in $workflowFiles) {
    $text = Get-Content $workflow.FullName -Raw
    foreach ($match in [regex]::Matches($text, 'uses:\s*([^\s@]+)@([^\s#]+)')) {
        if ($match.Groups[2].Value -notmatch '^[0-9a-f]{40}$') { throw "DEPENDENCY_POLICY_ACTION_NOT_PINNED:" + $match.Groups[1].Value }
    }
}
Write-Host "Dependency policy passed: centrally pinned packages, lock-file restore enabled, immutable Actions, covered license manifest, SBOM generation and no project-level version overrides or preview/floating package versions."
