@echo off
chcp 65001 >nul
title Copy File Tree - Context Menu Manager

set "SCRIPT_PATH=%~dp0get_tree.ps1"
set "MENU_NAME=Copy File Tree"
set "MENU_ICON=shell32.dll,3"

:MENU
cls
echo ====================================================
echo   "%MENU_NAME%" Context Menu Installer / Uninstaller
echo ====================================================
echo.
echo Detected script path: %SCRIPT_PATH%
if exist "%SCRIPT_PATH%" (
    echo Local script status:  [Found]
) else (
    echo Local script status:  [Not Found - Place this script in the same folder as get_tree.ps1]
)

reg query "HKCU\Software\Classes\Directory\shell\CopyFileTree" >nul 2>&1
if errorlevel 1 (
    echo Context menu status:  [Not Installed]
) else (
    echo Context menu status:  [Installed]
)

echo.
echo   [1] Install / Update Context Menu (Write current path)
echo   [2] Uninstall Context Menu (Remove all related registry entries)
echo   [0] Exit
echo.
echo Press a number key to select (1 / 2 / 0)...
choice /c 120 /n >nul

if errorlevel 3 exit /b
if errorlevel 2 goto :UNINSTALL
if errorlevel 1 goto :INSTALL
goto :MENU

:INSTALL
echo.
if not exist "%SCRIPT_PATH%" (
    echo [Error] get_tree.ps1 not found in the current directory. Installation canceled.
    echo Please place this file in the same folder as get_tree.ps1 and try again.
    echo.
    pause
    goto :MENU
)

echo Writing context menu registry entries...
echo.
call :AddKey "HKCU\Software\Classes\Directory\shell\CopyFileTree"
call :AddKey "HKCU\Software\Classes\Directory\Background\shell\CopyFileTree"
call :AddKey "HKCU\Software\Classes\Drive\shell\CopyFileTree"

echo.
echo Done! Shift + Right-click on a folder, directory background, or drive to use.
echo.
pause
goto :MENU

:UNINSTALL
echo.
echo Removing "%MENU_NAME%" context menu and registry entries...
echo.
call :RemoveKey "HKCU\Software\Classes\Directory\shell\CopyFileTree"
call :RemoveKey "HKCU\Software\Classes\Directory\Background\shell\CopyFileTree"
call :RemoveKey "HKCU\Software\Classes\Drive\shell\CopyFileTree"

echo.
echo Cleanup complete. Context menu entries have been removed (local get_tree.ps1 was kept).
echo.
pause
goto :MENU

:AddKey
set "err=0"
reg add "%~1" /ve /t REG_SZ /d "%MENU_NAME%" /f >nul 2>&1
if errorlevel 1 set "err=1"
reg add "%~1" /v "Icon" /t REG_SZ /d "%MENU_ICON%" /f >nul 2>&1
if errorlevel 1 set "err=1"
reg add "%~1\command" /ve /t REG_SZ /d "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%SCRIPT_PATH%\" -TargetPath \"%%V\.\"" /f >nul 2>&1
if errorlevel 1 set "err=1"

if "%err%"=="1" (
    echo [Failed] %~1
) else (
    echo [Added]  %~1
)
exit /b

:RemoveKey
reg query "%~1" >nul 2>&1
if errorlevel 1 (
    echo [Skipped] Not found: %~1
) else (
    reg delete "%~1" /f >nul 2>&1
    if errorlevel 1 (
        echo [Failed]  Unable to delete: %~1
    ) else (
        echo [Deleted] %~1
    )
)
exit /b