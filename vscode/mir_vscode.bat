@echo off
chcp 65001 >nul
setlocal EnableExtensions

set "SRC_USER=%APPDATA%\Code\User"
set "SRC_EXT=%USERPROFILE%\.vscode\extensions"
set "DST_ROOT=D:\Dropbox\toolkit\cfg\vscode"
set "DST_USER=%DST_ROOT%\User"
set "ROLLBACK=%TEMP%\vscode_pre_restore"

set XD_LIST="History" "workspaceStorage" "globalStorage" "sync"
set XF_LIST="*.vscdb*" "*.db" "*.db-wal" "*.db-shm" "*.log" "*.tmp"

set "FINAL_RC=0"
set "INSTALL_EXT=0"

:: 支持命令行直达（可用于创建“一键备份”/“一键回填”桌面快捷方式）
if /I "%~1"=="backup" goto :DO_BACKUP
if /I "%~1"=="restore" (
    set "INSTALL_EXT=0"
    goto :DO_RESTORE
)
if /I "%~1"=="restore-all" (
    set "INSTALL_EXT=1"
    goto :DO_RESTORE
)

:MENU
cls
echo ====================================================
echo   VS Code 配置双向同步工具
echo ====================================================
echo   本机配置 : %SRC_USER%
echo   备份目录 : %DST_USER%
echo ----------------------------------------------------
echo   [1] 一键备份     (本机 -^> Dropbox)
echo   [2] 一键回填覆盖 (Dropbox -^> 本机，仅覆盖配置文件)
echo   [3] 回填覆盖 + 按清单重装扩展 (extensions.txt)
echo   [0] 退出
echo ====================================================
choice /C 1230 /N /M "请按键选择 [1/2/3/0]: "
if errorlevel 4 exit /b 0
if errorlevel 3 (
    set "INSTALL_EXT=1"
    goto :DO_RESTORE
)
if errorlevel 2 (
    set "INSTALL_EXT=0"
    goto :DO_RESTORE
)
if errorlevel 1 goto :DO_BACKUP

:: ================= 一键备份 =================
:DO_BACKUP
echo.
echo [备份] 正在将本机 VS Code 配置同步至 Dropbox...

if not exist "%SRC_USER%" (
    echo [错误] 找不到本机配置目录: "%SRC_USER%"
    set "FINAL_RC=1"
    goto :FINISH
)

if not exist "%DST_ROOT%" mkdir "%DST_ROOT%"

:: 1. 镜像用户配置（排除缓存与数据库）
robocopy "%SRC_USER%" "%DST_USER%" /MIR /MT:8 /R:1 /W:1 /XJ /NP /NJH /XD %XD_LIST% /XF %XF_LIST%
set "RC1=%ERRORLEVEL%"

:: 2. 备份 extensions.json（作参考留档）
set "RC2=0"
if exist "%SRC_EXT%\extensions.json" (
    robocopy "%SRC_EXT%" "%DST_ROOT%" "extensions.json" /R:1 /W:1 /NP /NJH
    set "RC2=%ERRORLEVEL%"
)

:: 3. 导出可跨机安装的纯扩展 ID 清单
where code >nul 2>&1
if errorlevel 1 (
    echo [提示] 未找到 code 命令，跳过导出 extensions.txt。
) else (
    call code --list-extensions > "%DST_ROOT%\extensions.txt"
    echo [完成] 已导出扩展清单: "%DST_ROOT%\extensions.txt"
)

echo.
echo [备份结束] RC1=%RC1%, RC2=%RC2%
if %RC1% GEQ 8 set "FINAL_RC=%RC1%"
if %RC2% GEQ 8 set "FINAL_RC=%RC2%"
goto :FINISH

:: ================= 一键回填覆盖 =================
:DO_RESTORE
echo.
echo [回填] 准备从 Dropbox 覆盖本机 VS Code 配置...

:: 防空源熔断：避免空备份目录把本机配置清空
if not exist "%DST_USER%\settings.json" (
    echo [中止] 备份目录不存在或缺少 settings.json: "%DST_USER%"
    echo        为防止清空本机配置，已取消操作。
    set "FINAL_RC=1"
    goto :FINISH
)

:: 检测 VS Code 是否正在运行
tasklist /FI "IMAGENAME eq Code.exe" 2>nul | find /I "Code.exe" >nul
if not errorlevel 1 (
    echo [警告] 检测到 VS Code 正在运行！建议先关闭所有 VS Code 窗口后再回填，
    echo        否则正在运行的进程可能会在退出时将旧配置写回。
    echo.
)

echo   来源: %DST_USER%
echo   目标: %SRC_USER%
echo   范围: 仅覆盖配置文件（settings / keybindings / snippets 等）
echo   保护: 不会删除本机 History / workspaceStorage / globalStorage
echo   快照: 覆盖前自动将本机当前配置备份至 %ROLLBACK%
echo.
choice /C YN /N /M "确认执行回填覆盖？[Y/N]: "
if errorlevel 2 (
    echo 已取消回填。
    goto :FINISH
)

if not exist "%SRC_USER%" mkdir "%SRC_USER%"

:: 覆盖前自动留存本机快照（毫秒级，便于手滑回退）
robocopy "%SRC_USER%" "%ROLLBACK%" /MIR /MT:8 /R:1 /W:1 /XJ /NP /NJH /NJS /NFL /NDL /XD %XD_LIST% /XF %XF_LIST% >nul
echo [快照] 已保存覆盖前的本机配置到: %ROLLBACK%

:: 执行配置回填覆盖（带 /XD 保证不误删本机缓存和工作区状态）
robocopy "%DST_USER%" "%SRC_USER%" /MIR /MT:8 /R:1 /W:1 /XJ /NP /NJH /XD %XD_LIST% /XF %XF_LIST%
set "RC1=%ERRORLEVEL%"

:: 若选择 [3] 或传入 restore-all，按 extensions.txt 自动安装扩展
if "%INSTALL_EXT%"=="1" (
    echo.
    if exist "%DST_ROOT%\extensions.txt" (
        where code >nul 2>&1
        if errorlevel 1 (
            echo [提示] 未找到 code 命令，跳过扩展自动安装。
        ) else (
            echo [扩展] 正在按 extensions.txt 安装扩展...
            for /f "usebackq tokens=*" %%E in ("%DST_ROOT%\extensions.txt") do (
                echo   -^> 安装: %%E
                call code --install-extension "%%E"
            )
        )
    ) else (
        echo [提示] 未找到扩展清单: "%DST_ROOT%\extensions.txt"
    )
)

echo.
echo [回填结束] RC1=%RC1%
if %RC1% GEQ 8 set "FINAL_RC=%RC1%"
goto :FINISH

:FINISH
echo.
if not "%FINAL_RC%"=="0" (
    echo 操作结束，存在错误（退出码: %FINAL_RC%）。
) else (
    echo 操作顺利完成。
)
pause
exit /b %FINAL_RC%