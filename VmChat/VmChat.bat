@echo off
chcp 65001 >nul
title VmChat 一键编译运行

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "DIR=D:\Protable\VmChat"
if not exist "D:\" set "DIR=%~dp0out"
set "SRC=%~dp0VmChat.cs"
set "EXE=%DIR%\VmChat.exe"

echo ==============================
echo        VmChat 一键编译
echo ==============================

if not exist "%CSC%" (
    echo [错误] 找不到 C# 编译器！
    pause
    exit /b 1
)

if not exist "%SRC%" (
    echo [错误] 找不到同级目录下的 VmChat.cs！
    pause
    exit /b 1
)

if not exist "%DIR%" mkdir "%DIR%"

tasklist /fi "imagename eq VmChat.exe" 2>nul | find /i "VmChat.exe" >nul
if not errorlevel 1 (
    echo.
    echo [0/2] 检测到运行中的 VmChat，正在关闭以进行热更新...
    taskkill /f /im VmChat.exe >nul 2>nul
    timeout /t 1 /nobreak >nul
)

echo.
echo [1/2] 正在编译...

"%CSC%" /target:winexe /optimize+ /codepage:65001 /out:"%EXE%" ^
 /r:System.dll ^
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
echo [2/2] 正在启动 VmChat...
start "" "%EXE%"

echo.
echo [完成] VmChat 已启动！输出路径: %EXE%
timeout /t 2 >nul
exit