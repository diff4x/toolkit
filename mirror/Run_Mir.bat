@echo off
setlocal EnableExtensions

set "SCRIPT=%~dp0Mir_Engine.ps1"

if not exist "%SCRIPT%" (
    echo ERROR: Cannot find Mir_Engine.ps1.
    echo Put %~nx0, Mir_Engine.ps1, and mirror_config.json in the same folder.
    pause
    exit /b 1
)

:: Auto-elevate to Administrator (for Defender exclusion management)
net session >nul 2>&1
if not "%ERRORLEVEL%"=="0" (
    echo Requesting Administrator privileges...
    set "SELF=%~f0"
    set "ARGS=%*"
    if defined ARGS (
        powershell.exe -NoLogo -NoProfile -Command "Start-Process -FilePath $env:SELF -ArgumentList $env:ARGS -Verb RunAs"
    ) else (
        powershell.exe -NoLogo -NoProfile -Command "Start-Process -FilePath $env:SELF -Verb RunAs"
    )
    exit /b
)

powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
set "RC=%ERRORLEVEL%"

echo.
if not "%RC%"=="0" (
    echo Mirror finished with warnings or errors. Exit code: %RC%
) else (
    echo Mirror finished cleanly. Exit code: 0
)

pause
exit /b %RC%