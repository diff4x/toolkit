
@echo off
chcp 65001 >nul
title MiniView 一键编译运行

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "DIR=D:\Protable\MiniView"
set "SRC=%~dp0MiniView.cs"
set "EXE=%DIR%\MiniView.exe"
set "WPF=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"

echo ==============================
echo      MiniView 一键编译
echo ==============================

if not exist "%CSC%" (
    echo [错误] 找不到 C# 编译器！
    pause
    exit /b 1
)

if not exist "%SRC%" (
    echo [错误] 找不到同级目录下的 MiniView.cs！
    pause
    exit /b 1
)

if not exist "%DIR%" mkdir "%DIR%"

echo.
echo [1/2] 正在编译...

"%CSC%" /target:winexe /optimize+ /out:"%EXE%" ^
 /r:"%WPF%\PresentationCore.dll" ^
 /r:"%WPF%\PresentationFramework.dll" ^
 /r:"%WPF%\WindowsBase.dll" ^
 /r:System.Xaml.dll ^
 "%SRC%"

if errorlevel 1 (
    echo.
    echo [失败] 编译出错！
    pause
    exit /b 1
)

echo.
echo [2/2] 正在启动 MiniView...
start "" "%EXE%"

echo [完成] MiniView 已启动！
timeout /t 2 >nul
exit
