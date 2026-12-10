# Automated build script for ClipView Standalone Installer EXE
$ErrorActionPreference = 'Stop'

$scriptDir = $PSScriptRoot
$rootDir = [System.IO.Path]::GetFullPath((Join-Path $scriptDir ".."))
Set-Location -Path $rootDir

$distDir = Join-Path $rootDir "dist"
$tempPublishDir = Join-Path $rootDir "tools\Installer\temp_publish"
$zipPath = Join-Path $rootDir "tools\Installer\app.zip"
$appProject = Join-Path $rootDir "src\VideoSorter.App\VideoSorter.App.csproj"
$installerProject = Join-Path $rootDir "tools\Installer\Installer.csproj"
$outputExe = Join-Path $distDir "VideoSorterSetup.exe"

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "         Building ClipView Standalone Setup EXE           " -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host ""

# 1. Clean previous build artifacts
if (Test-Path $distDir) { Remove-Item -Path $distDir -Recurse -Force -ErrorAction SilentlyContinue }
if (Test-Path $tempPublishDir) { Remove-Item -Path $tempPublishDir -Recurse -Force -ErrorAction SilentlyContinue }
if (Test-Path $zipPath) { Remove-Item -Path $zipPath -Force -ErrorAction SilentlyContinue }

New-Item -ItemType Directory -Path $distDir -Force | Out-Null
New-Item -ItemType Directory -Path $tempPublishDir -Force | Out-Null

# 2. Publish VideoSorter.App self-contained Release build.
# PublishReadyToRun is deliberately NOT overridden here any more. The csproj sets it True for
# Release, and the previous "-p:PublishReadyToRun=false" silently cancelled that, so every shipped
# build paid full JIT cost on each cold start.
Write-Host "[1/4] Publishing self-contained VideoSorter.App Release build (ReadyToRun)..." -ForegroundColor Yellow
dotnet publish $appProject -c Release -r win-x64 --self-contained -p:PublishTrimmed=false -o $tempPublishDir -nologo -v minimal -consoleloggerparameters:NoSummary
if ($LASTEXITCODE -ne 0) {
    Write-Host "ERROR: Release publish failed." -ForegroundColor Red
    exit 1
}

$appExe = Join-Path $tempPublishDir "VideoSorter.App.exe"
if (-not (Test-Path $appExe)) {
    Write-Host "ERROR: publish did not produce VideoSorter.App.exe." -ForegroundColor Red
    exit 1
}
$appVersion = (Get-Item $appExe).VersionInfo.ProductVersion
Write-Host "        Payload version: $appVersion" -ForegroundColor DarkGray

# 3. Create app.zip payload archive.
# ZipFile.CreateFromDirectory rather than Compress-Archive: the payload is ~600 MB across a few
# thousand files, and Compress-Archive takes minutes on that.
Write-Host "[2/4] Compressing application payload into app.zip..." -ForegroundColor Yellow
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $tempPublishDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

# 4. Build single-file Installer executable
Write-Host "[3/4] Compiling VideoSorterSetup.exe..." -ForegroundColor Yellow
dotnet publish $installerProject -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -nologo -v minimal -consoleloggerparameters:NoSummary
if ($LASTEXITCODE -ne 0) {
    Write-Host "ERROR: Installer build failed." -ForegroundColor Red
    exit 1
}

# Located by search rather than by a hardcoded TFM path, which silently breaks the build script
# on any target-framework bump.
$installerBinDir = Join-Path $rootDir "tools\Installer\bin\Release"
$publishedExe = Get-ChildItem -Path $installerBinDir -Filter "VideoSorterSetup.exe" -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.DirectoryName -like "*publish*" } |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1

if ($null -ne $publishedExe) {
    Copy-Item -Path $publishedExe.FullName -Destination $outputExe -Force
} else {
    Write-Host "ERROR: Could not locate a published VideoSorterSetup.exe under tools\Installer\bin\Release." -ForegroundColor Red
    exit 1
}

# 5. Clean temporary build directories
Write-Host "[4/4] Cleaning up temporary packaging files..." -ForegroundColor Yellow
Remove-Item -Path $tempPublishDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path $zipPath -Force -ErrorAction SilentlyContinue

if (Test-Path $outputExe) {
    $sizeMB = [math]::Round((Get-Item $outputExe).Length / 1MB, 2)
    Write-Host ""
    Write-Host "==========================================================" -ForegroundColor Green
    Write-Host " SUCCESS: Standalone Installer generated!" -ForegroundColor Green
    Write-Host " File: $outputExe ($sizeMB MB)" -ForegroundColor Green
    Write-Host "==========================================================" -ForegroundColor Green
} else {
    Write-Host "ERROR: Output setup EXE was not found at $outputExe" -ForegroundColor Red
    exit 1
}
