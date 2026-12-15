<#
.SYNOPSIS
Builds a self-contained x64 MSIX package for Microsoft Store submission or local sideloading.
#>
param(
    [string]$Version = "",
    [string]$PackageIdentity = "Nabilrn.DynamicDesktopConsole",
    [string]$Publisher = "CN=CAF24D94-72B4-4D11-A38A-43BBCD3985A5",
    [string]$PublisherDisplayName = "Nabilrn",
    [string]$OutputDir = "artifacts"
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$props = Get-Content (Join-Path $repoRoot "Directory.Build.props") -Raw
    $Version = $props.Project.PropertyGroup.Version.Trim()
}

# Microsoft Store MSIX requires 4-part version with 4th segment = 0 (Major.Minor.Build.0)
$parts = $Version.Split('.')
while ($parts.Length -lt 3) { $parts += '0' }
$msixVersion = "$($parts[0]).$($parts[1]).$($parts[2]).0"

$makeAppx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Filter makeappx.exe -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -like "*\x64\makeappx.exe" } |
    Sort-Object FullName -Descending |
    Select-Object -First 1

if (-not $makeAppx) {
    throw "makeappx.exe not found. Install the Windows 10/11 SDK to build MSIX packages."
}

$sdkBin = $makeAppx.DirectoryName
$makePri = Join-Path $sdkBin "makepri.exe"

$outFull = Join-Path $repoRoot $OutputDir
$stageDir = Join-Path $outFull "msix-stage"
if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

$tmpLockDir = Join-Path $env:TEMP ("ddc-msix-locks-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Path $tmpLockDir -Force | Out-Null
try {
    Write-Output "Publishing self-contained win-x64 payload (v$msixVersion)..."
    $lockProp = "-p:NuGetLockFilePath=$tmpLockDir\`$(MSBuildProjectName).lock.json"
    dotnet publish (Join-Path $repoRoot "src\App\App.csproj") `
        -c Release `
        -r win-x64 `
        --self-contained true `
        $lockProp `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $stageDir
    if ($LASTEXITCODE -ne 0) { throw "Self-contained dotnet publish failed ($LASTEXITCODE)" }
} finally {
    Remove-Item $tmpLockDir -Recurse -Force -ErrorAction SilentlyContinue
}

Copy-Item (Join-Path $repoRoot "packaging\msix\Assets") (Join-Path $stageDir "Assets") -Recurse -Force
# StoreListingLogo.png is for Partner Center upload, not needed inside MSIX payload
Remove-Item (Join-Path $stageDir "Assets\StoreListingLogo.png") -ErrorAction SilentlyContinue

$manifest = Get-Content (Join-Path $repoRoot "packaging\msix\AppxManifest.xml") -Raw
$manifest = $manifest.Replace("__PACKAGE_IDENTITY__", $PackageIdentity)
$manifest = $manifest.Replace("__PUBLISHER__", $Publisher)
$manifest = $manifest.Replace("__PUBLISHER_DISPLAY_NAME__", $PublisherDisplayName)
$manifest = $manifest.Replace("__VERSION__", $msixVersion)

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$manifestPath = Join-Path $stageDir "AppxManifest.xml"
[System.IO.File]::WriteAllText($manifestPath, $manifest, $utf8NoBom)

if (Test-Path $makePri) {
    $priCfg = Join-Path $env:TEMP "ddc-priconfig.xml"
    Write-Output "Generating resources.pri using $makePri..."
    & $makePri createconfig /cf $priCfg /dq en-US /o
    if ($LASTEXITCODE -ne 0) { throw "makepri createconfig failed ($LASTEXITCODE)" }
    & $makePri new /pr $stageDir /cf $priCfg /mn $manifestPath /of (Join-Path $stageDir "resources.pri") /o
    if ($LASTEXITCODE -ne 0) { throw "makepri new failed ($LASTEXITCODE)" }
    Remove-Item $priCfg -Force -ErrorAction SilentlyContinue
}

$msixPath = Join-Path $outFull "DynamicDesktopConsole-$Version-win-x64.msix"
if (Test-Path $msixPath) { Remove-Item $msixPath -Force }

Write-Output "Packing MSIX using $($makeAppx.FullName)..."
& $makeAppx.FullName pack /v /o /d $stageDir /p $msixPath
if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed ($LASTEXITCODE)" }

$hash = (Get-FileHash $msixPath -Algorithm SHA256).Hash.ToLower()
"$hash  $(Split-Path $msixPath -Leaf)" | Set-Content "$msixPath.sha256" -Encoding ascii

Remove-Item $stageDir -Recurse -Force
Write-Output "Created $msixPath ($((Get-Item $msixPath).Length) bytes) SHA-256 $hash"
