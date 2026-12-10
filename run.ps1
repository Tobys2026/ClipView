# Builds VideoSorter and launches the compiled exe. Mirrors run.bat so both entry points behave identically.
# Usage:  .\run.ps1          build then launch
#         .\run.ps1 -NoBuild launch the last build immediately
[CmdletBinding()]
param(
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'

Set-Location -Path $PSScriptRoot

$project = 'src\VideoSorter.App\VideoSorter.App.csproj'
$binRoot = 'src\VideoSorter.App\bin\Debug'

# Kill any running instance so the exe file lock is released for building
$running = Get-Process -Name 'VideoSorter.App' -ErrorAction SilentlyContinue
if ($running) {
    Write-Host 'Stopping existing VideoSorter.App instance...'
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 750
}

if (-not $NoBuild) {
    Write-Host 'Building VideoSorter...'
    dotnet build $project -nologo -v minimal -consoleloggerparameters:NoSummary
    if ($LASTEXITCODE -ne 0) {
        Write-Host ''
        Write-Host 'BUILD FAILED. See errors above.'
        exit 1
    }
}

# Locate the built exe rather than hardcoding the target framework / runtime identifier folder
$exe = Get-ChildItem -Path $binRoot -Filter 'VideoSorter.App.exe' -Recurse -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1

if (-not $exe) {
    Write-Host ''
    Write-Host "ERROR: Could not find a built VideoSorter.App.exe under: $binRoot"
    if ($NoBuild) { Write-Host 'You passed -NoBuild but nothing has been built yet.' }
    Write-Host "Try running: dotnet build `"$project`""
    exit 1
}

# Launch from the exe's own folder so relative asset paths resolve
Write-Host 'Launching VideoSorter...'
$proc = Start-Process -FilePath $exe.FullName -WorkingDirectory $exe.DirectoryName -PassThru

# A WinUI startup crash kills the process with no console output at all, so without this check
# a failed launch is indistinguishable from a successful one. Report it instead of vanishing.
Start-Sleep -Seconds 6
$proc.Refresh()
if ($proc.HasExited) {
    Write-Host ''
    Write-Host "*** VideoSorter exited during startup (code $($proc.ExitCode) / 0x$('{0:X8}' -f $proc.ExitCode)). Last 40 log lines: ***" -ForegroundColor Red
    Write-Host ''
    $log = Get-ChildItem (Join-Path $env:LOCALAPPDATA 'VideoSorter\logs\log-*.txt') -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($log) { Get-Content $log.FullName -Tail 40 } else { Write-Host '(no log file found)' }
    exit 1
}

Write-Host 'VideoSorter is running.'
