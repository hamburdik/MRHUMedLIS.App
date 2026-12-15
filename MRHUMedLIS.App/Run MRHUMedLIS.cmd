@echo off
setlocal
cd /d "%~dp0"
set "MRHU_ROOT=%~dp0"

powershell -NoProfile -ExecutionPolicy Bypass -Command "$c = Get-Content (Join-Path $env:MRHU_ROOT 'appsettings.json') -Raw | ConvertFrom-Json; $dir = $env:MRHUMEDLIS_DATA_DIRECTORY; if (-not $dir) { $dir = [Environment]::ExpandEnvironmentVariables($c.Database.Directory) }; if (Test-Path (Join-Path $dir $c.Database.KeyFile)) { exit 0 } else { exit 2 }"
if errorlevel 2 (
    echo First run on this computer: creating the protected database key.
    echo.
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Database\SetupDatabase.ps1"
    if errorlevel 1 (
        echo.
        echo Database setup did not complete. Read the message above, then run this file again.
        pause
        exit /b 1
    )
    echo.
)

start "" "%~dp0MRHUMedLIS.App.exe"
exit /b 0
