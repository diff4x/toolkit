
@echo off
chcp 65001 >nul
setlocal EnableExtensions
title Windows Terminal Backup & Restore

set "BACKUP=D:\Dropbox\toolkit\cfg\terminal\backup"

:MENU
cls
echo ==========================================
echo       Windows Terminal 配置备份工具
echo ==========================================
echo.
echo   [1] 一键导出所有配置
echo   [2] 一键导入并恢复配置
echo   [3] 打开备份目录
echo   [0] 退出
echo.
echo ==========================================
set /p "CHOICE=请选择操作: "

if "%CHOICE%"=="1" goto EXPORT
if "%CHOICE%"=="2" goto IMPORT
if "%CHOICE%"=="3" (
    if exist "%BACKUP%" (
        explorer "%BACKUP%"
    ) else (
        echo 备份目录尚不存在。
        pause
    )
    goto MENU
)
if "%CHOICE%"=="0" exit /b
goto MENU

:EXPORT
cls
echo 正在导出 Windows Terminal 配置...
echo.

if not exist "%BACKUP%" mkdir "%BACKUP%"

set "FOUND=0"

if exist "%LOCALAPPDATA%\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json" (
    mkdir "%BACKUP%\Stable" 2>nul
    copy /y "%LOCALAPPDATA%\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json" "%BACKUP%\Stable\settings.json" >nul
    echo [成功] Stable 版本
    set "FOUND=1"
)

if exist "%LOCALAPPDATA%\Packages\Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe\LocalState\settings.json" (
    mkdir "%BACKUP%\Preview" 2>nul
    copy /y "%LOCALAPPDATA%\Packages\Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe\LocalState\settings.json" "%BACKUP%\Preview\settings.json" >nul
    echo [成功] Preview 版本
    set "FOUND=1"
)

if exist "%LOCALAPPDATA%\Microsoft\Windows Terminal\settings.json" (
    mkdir "%BACKUP%\Unpackaged" 2>nul
    copy /y "%LOCALAPPDATA%\Microsoft\Windows Terminal\settings.json" "%BACKUP%\Unpackaged\settings.json" >nul
    echo [成功] Unpackaged 版本
    set "FOUND=1"
)

echo.
if "%FOUND%"=="0" (
    echo [提示] 没有找到 Windows Terminal 配置文件。
) else (
    echo [完成] 配置导出成功！
    echo 备份位置：%BACKUP%
)
pause
goto MENU

:IMPORT
cls
echo ==========================================
echo             恢复配置
echo ==========================================
echo.
echo 注意：恢复操作会覆盖当前配置！
echo 当前配置会先自动备份到原文件名.bak
echo.
set /p "CONFIRM=确认继续？(Y/N): "
if /i not "%CONFIRM%"=="Y" goto MENU

set "RESTORED=0"

call :RESTORE "%BACKUP%\Stable\settings.json" "%LOCALAPPDATA%\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json"
call :RESTORE "%BACKUP%\Preview\settings.json" "%LOCALAPPDATA%\Packages\Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe\LocalState\settings.json"
call :RESTORE "%BACKUP%\Unpackaged\settings.json" "%LOCALAPPDATA%\Microsoft\Windows Terminal\settings.json"

echo.
if "%RESTORED%"=="0" (
    echo [提示] 没有找到可恢复的备份文件。
) else (
    echo [完成] 配置恢复成功！
    echo 请重新启动 Windows Terminal。
)
pause
goto MENU

:RESTORE
if not exist "%~1" exit /b
if exist "%~2" (
    copy /y "%~2" "%~2.bak" >nul
)
for %%A in ("%~2") do if not exist "%%~dpA" mkdir "%%~dpA"
copy /y "%~1" "%~2" >nul
if errorlevel 1 (
    echo [失败] %~2
) else (
    echo [成功] %~2
    set "RESTORED=1"
)
exit /b
