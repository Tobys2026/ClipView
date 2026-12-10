# Startup smoke test: builds VideoSorter, launches it, and verifies a real window appears.
# Exit code 0 = the app actually starts. Non-zero = it does not, with the reason printed.
#
# Run this after ANY package change, XAML change, or new feature. It is the cheapest way to
# catch "the app no longer starts" at the moment you cause it, instead of hours later.
#
# Usage:  .\smoke.ps1            build then verify
#         .\smoke.ps1 -NoBuild   verify the last build
[CmdletBinding()]
param(
    [switch]$NoBuild,
    [int]$TimeoutSeconds = 30
)

Set-Location -Path $PSScriptRoot

$project = 'src\VideoSorter.App\VideoSorter.App.csproj'
$binRoot = 'src\VideoSorter.App\bin\Debug'
$logDir  = Join-Path $env:LOCALAPPDATA 'VideoSorter\logs'

function Fail($message) {
    Write-Host ''
    Write-Host "SMOKE TEST FAILED: $message" -ForegroundColor Red
    Write-Host ''
    $log = Get-ChildItem (Join-Path $logDir 'log-*.txt') -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($log) {
        Write-Host "--- last 40 lines of $($log.Name) ---" -ForegroundColor Yellow
        Get-Content $log.FullName -Tail 40
    } else {
        Write-Host '(no log file found)' -ForegroundColor Yellow
    }
    exit 1
}

Get-Process -Name 'VideoSorter.App' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

if (-not $NoBuild) {
    Write-Host 'Building...'
    # Keep the build quiet on success; surface the full output only when it actually fails.
    $buildOutput = dotnet build $project -nologo -v quiet -consoleloggerparameters:NoSummary 2>&1
    if ($LASTEXITCODE -ne 0) {
        $buildOutput | ForEach-Object { Write-Host $_ }
        Fail 'build failed (see errors above)'
    }
}

$exe = Get-ChildItem -Path $binRoot -Filter 'VideoSorter.App.exe' -Recurse -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $exe) { Fail "no built VideoSorter.App.exe under $binRoot" }

# Mark the log so we only report entries from this run.
$startedAt = Get-Date
Write-Host "Launching $($exe.Name)..."
$proc = Start-Process -FilePath $exe.FullName -WorkingDirectory $exe.DirectoryName -PassThru

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 500
    $proc.Refresh()

    if ($proc.HasExited) {
        $code = $proc.ExitCode
        $hex = ('0x{0:X8}' -f $code)
        $hint = ''
        # 0xC0000409 / 0xC000027B are the WinUI fail-fast + stowed-exception pair. They bypass
        # managed handlers entirely, so the app dies with no console output at all.
        if ($code -eq -1073741189) { $hint = ' (STATUS_STACK_BUFFER_OVERRUN - WinUI fail-fast, usually a XAML parse or WinRT activation failure)' }
        Fail "process exited during startup with code $code / $hex$hint"
    }

    if ($proc.MainWindowHandle -ne 0) {
        Write-Host ''
        Write-Host "SMOKE TEST PASSED: window '$($proc.MainWindowTitle)' is up after $([int]((Get-Date) - $startedAt).TotalSeconds)s." -ForegroundColor Green
        Stop-Process -Id $proc.Id -Force
        exit 0
    }
}

Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
Fail "no window appeared within ${TimeoutSeconds}s (process was still alive but never showed UI)"
