@echo off
chcp 65001 >nul
title MiniRec 一键编译运行

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "DIR=D:\Protable\MiniRec"
set "SRC=%~dp0MiniRec.cs"
set "EXE=%DIR%\MiniRec.exe"

echo ==============================
echo       MiniRec 一键编译
echo ==============================

if not exist "%CSC%" (
    echo [错误] 找不到 C# 编译器！
    pause
    exit /b 1
)

if not exist "%SRC%" (
    echo [错误] 找不到同级目录下的 MiniRec.cs！
    pause
    exit /b 1
)

if not exist "%DIR%" mkdir "%DIR%"

tasklist /fi "imagename eq MiniRec.exe" 2>nul | find /i "MiniRec.exe" >nul
if not errorlevel 1 (
    echo.
    echo [提示] 检测到 MiniRec 正在运行（若正在录音，强行关闭会导致当前录音中断）。
    choice /c YN /n /m "是否结束旧进程并覆盖编译？[Y/N]: "
    if errorlevel 2 (
        echo.
        echo [取消] 已中止编译，未关闭当前运行的 MiniRec。
        timeout /t 2 >nul
        exit /b 0
    )
    echo [0/2] 正在关闭旧进程...
    taskkill /f /im MiniRec.exe >nul 2>nul
    timeout /t 1 /nobreak >nul
)

echo.
echo [1/2] 正在编译...

"%CSC%" /target:winexe /optimize+ /out:"%EXE%" ^
 /r:System.Windows.Forms.dll ^
 /r:System.Drawing.dll ^
 "%SRC%"

if errorlevel 1 (
    echo.
    echo [失败] 编译出错！
    pause
    exit /b 1
)

echo.
echo [2/2] 正在启动 MiniRec...
start "" "%EXE%"

echo.
echo [完成] MiniRec 已启动！
timeout /t 2 >nul
exit