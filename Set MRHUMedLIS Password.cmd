@echo off
setlocal EnableExtensions
title MRHUMedLIS - change an account password

rem Double-click to set a new password for mrhu.superuser on this computer.
rem Optional argument: a different account name, for example
rem     "Set MRHUMedLIS Password.cmd" lab.tech01
rem Works from the repository root and from a deployment folder.

set "ACCOUNT=%~1"
if "%ACCOUNT%"=="" set "ACCOUNT=mrhu.superuser"

if exist "%~dp0MRHUMedLIS.App.exe" set "DEPLOY_DIR=%~dp0"

for %%D in (
    "MRHUMedLIS.App\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64"
    "MRHUMedLIS.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64"
    "MRHUMedLIS.App\bin\x86\Release\net10.0-windows10.0.19041.0\win-x86"
    "MRHUMedLIS.App\bin\x86\Debug\net10.0-windows10.0.19041.0\win-x86"
) do if not defined DEPLOY_DIR if exist "%~dp0%%~D\MRHUMedLIS.App.exe" set "DEPLOY_DIR=%~dp0%%~D\"

if not defined DEPLOY_DIR for /f "delims=" %%F in ('dir /b /s /a-d "%~dp0MRHUMedLIS.App.exe" 2^>nul') do if not defined DEPLOY_DIR set "DEPLOY_DIR=%%~dpF"

if defined DEPLOY_DIR goto :appfound
echo.
echo Could not find MRHUMedLIS.App.exe next to this file or in its build and publish folders.
echo Copy this file into the folder that contains MRHUMedLIS.App.exe, then double-click it again.
echo.
pause
exit /b 1

:appfound
set "EXE=%DEPLOY_DIR%MRHUMedLIS.App.exe"
echo Application folder: %DEPLOY_DIR%

tasklist /FI "IMAGENAME eq MRHUMedLIS.App.exe" /NH 2>nul | %SystemRoot%\System32\find.exe /i "MRHUMedLIS.App.exe" >nul
if errorlevel 1 goto :notrunning
echo.
echo MRHUMedLIS is still running and can hold the database open. Close its windows,
echo then double-click this file again.
echo.
pause
exit /b 1

:notrunning
set "MRHU_ROOT=%DEPLOY_DIR%"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$c = Get-Content (Join-Path $env:MRHU_ROOT 'appsettings.json') -Raw | ConvertFrom-Json; $dir = $env:MRHUMEDLIS_DATA_DIRECTORY; if (-not $dir) { $dir = [Environment]::ExpandEnvironmentVariables($c.Database.Directory) }; if (Test-Path (Join-Path $dir $c.Database.KeyFile)) { exit 0 } else { exit 2 }"
if not errorlevel 2 goto :prompt

echo.
echo First run on this computer: creating the protected database key.
echo You will be asked once for the database encryption password. Pick one you can keep,
echo because the encrypted laboratory data cannot be recovered without it.
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%DEPLOY_DIR%Database\SetupDatabase.ps1"
if not errorlevel 1 goto :prompt
echo.
echo Database setup did not complete, so no password was changed.
echo Read the message above, then double-click this file again.
echo.
pause
exit /b 1

:prompt
echo.
echo The application will now ask for the new %ACCOUNT% password twice, to confirm it.
echo At least 8 characters, at most 72 bytes, and different from the password in use.
echo If the database does not exist yet, this run also creates and seeds it.
echo.
start "" /wait "%EXE%" --set-password "%ACCOUNT%"
set "RC=%ERRORLEVEL%"
echo.
if "%RC%"=="0" goto :ok
echo Nothing was changed. Exit code %RC%: 1 rejected the change, 2 means the command never ran.
echo.
pause
exit /b %RC%

:ok
echo Password updated for %ACCOUNT%. Sign in with the new password.
echo The seeded-default-password prompt will not appear for this account again.
echo.
pause
exit /b 0
