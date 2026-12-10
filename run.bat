@echo off
setlocal enabledelayedexpansion

set PROJECT=src\VideoSorter.App\VideoSorter.App.csproj
set BINROOT=src\VideoSorter.App\bin\Debug
set SKIPBUILD=0

cd /d "%~dp0"

:: --no-build / -n launches the last build immediately, skipping the ~15s incremental build
if /i "%~1"=="--no-build" set SKIPBUILD=1
if /i "%~1"=="-n" set SKIPBUILD=1

:: Kill any running instance so the exe file lock is released for building
tasklist /FI "IMAGENAME eq VideoSorter.App.exe" 2>nul | find /I "VideoSorter.App.exe" >nul
if not errorlevel 1 (
    echo Stopping existing VideoSorter.App instance...
    taskkill /IM VideoSorter.App.exe /F >nul 2>&1
    timeout /t 1 /nobreak >nul
)

if "%SKIPBUILD%"=="1" goto :launch

echo Building VideoSorter...
dotnet build "%PROJECT%" -nologo -v minimal -consoleloggerparameters:NoSummary
if errorlevel 1 (
    echo.
    echo BUILD FAILED. See errors above.
    pause
    exit /b 1
)

:launch
:: Locate the built exe rather than hardcoding the target framework / runtime identifier folder
set EXE=
for /f "delims=" %%f in ('dir /b /s "%BINROOT%\VideoSorter.App.exe" 2^>nul') do set EXE=%%f

if not defined EXE (
    echo.
    echo ERROR: Could not find a built VideoSorter.App.exe under:
    echo   %BINROOT%
    if "%SKIPBUILD%"=="1" echo You passed --no-build but nothing has been built yet.
    echo Try running: dotnet build "%PROJECT%"
    pause
    exit /b 1
)

:: Launch from the exe's own folder so relative asset paths resolve, and detach so this window closes
for %%d in ("%EXE%") do set EXEDIR=%%~dpd

echo Launching VideoSorter...
start "" /d "%EXEDIR%" "%EXE%"

:: A WinUI startup crash kills the process with no console output at all, so without this check
:: a failed launch is indistinguishable from a successful one. Report it instead of vanishing.
timeout /t 6 /nobreak >nul
tasklist /FI "IMAGENAME eq VideoSorter.App.exe" 2>nul | find /I "VideoSorter.App.exe" >nul
if errorlevel 1 (
    echo.
    echo *** VideoSorter exited during startup. Last 40 log lines: ***
    echo.
    powershell -NoProfile -Command "Get-ChildItem $env:LOCALAPPDATA\VideoSorter\logs\log-*.txt | Sort-Object LastWriteTime -Descending | Select-Object -First 1 | Get-Content -Tail 40"
    echo.
    pause
    exit /b 1
)

echo VideoSorter is running.
