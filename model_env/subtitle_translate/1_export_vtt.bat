<# :
@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul

echo ==============================================================
echo          [1/3] MKV 内嵌字幕批量导出工具 (读取 config.json)
echo ==============================================================
echo.

:: 自动定位 PowerShell 7 LTS (pwsh.exe)
set "PWSH="
where pwsh >nul 2>&1
if not errorlevel 1 (
    set "PWSH=pwsh"
) else if exist "%ProgramFiles%\PowerShell\7\pwsh.exe" (
    set "PWSH=%ProgramFiles%\PowerShell\7\pwsh.exe"
) else if exist "%LOCALAPPDATA%\Microsoft\powershell\pwsh.exe" (
    set "PWSH=%LOCALAPPDATA%\Microsoft\powershell\pwsh.exe"
)

if "%PWSH%"=="" (
    echo [错误] 未检测到 PowerShell 7 ^(pwsh.exe^)！
    echo 请运行: winget install --id Microsoft.PowerShell --source winget
    pause
    exit /b 1
)

set "SCRIPT_PATH=%~f0"
"%PWSH%" -NoProfile -ExecutionPolicy Bypass -Command "$code = (Get-Content -LiteralPath $env:SCRIPT_PATH -Raw -Encoding UTF8) -replace '(?s).*<# ---PS--- #>'; & ([ScriptBlock]::Create($code))"

echo.
echo ==============================================================
echo [完成] MKV 字幕导出流程结束
echo ==============================================================
pause
exit /b
#>

<# ---PS--- #>
[Console]::InputEncoding  = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

function Resolve-ConfigPath {
    param([string]$pathValue, [string]$baseDir)
    if ([string]::IsNullOrWhiteSpace($pathValue)) { return "" }
    return [System.IO.Path]::GetFullPath($pathValue, $baseDir)
}

$scriptDir  = Split-Path -Parent $env:SCRIPT_PATH
$configPath = Join-Path $scriptDir "config.json"

if (-not (Test-Path -LiteralPath $configPath)) {
    Write-Host "[错误] 未找到同级配置文件: $configPath" -ForegroundColor Red
    return
}

try {
    $cfg = [System.IO.File]::ReadAllText($configPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
} catch {
    Write-Host "[错误] config.json 解析失败，请检查 JSON 语法（反斜杠需双写 \\）: $($_.Exception.Message)" -ForegroundColor Red
    return
}

$ffmpeg       = Resolve-ConfigPath $cfg.paths.ffmpeg $scriptDir
$srcDir       = Resolve-ConfigPath $cfg.paths.video_dir $scriptDir
$outDir       = Resolve-ConfigPath $cfg.paths.raw_vtt_dir $scriptDir
$preferLang   = if ($cfg.extract.prefer_lang) { [string]$cfg.extract.prefer_lang } else { "eng" }
$skipExisting = if ($null -ne $cfg.extract.skip_existing) { [bool]$cfg.extract.skip_existing } else { $true }

if (-not (Test-Path -LiteralPath $ffmpeg)) {
    Write-Host "[错误] 找不到 ffmpeg: $ffmpeg" -ForegroundColor Red
    return
}
if (-not (Test-Path -LiteralPath $srcDir)) {
    Write-Host "[错误] 视频源目录不存在: $srcDir" -ForegroundColor Red
    return
}
if (-not (Test-Path -LiteralPath $outDir)) {
    [void][System.IO.Directory]::CreateDirectory($outDir)
}

Write-Host "[配置] $configPath" -ForegroundColor DarkCyan
Write-Host "[来源] $srcDir (优先轨道: $preferLang)" -ForegroundColor Cyan
Write-Host "[输出] $outDir" -ForegroundColor Cyan
Write-Host ""

$mkvFiles = @(Get-ChildItem -LiteralPath $srcDir -Filter "*.mkv" -Recurse -File | Sort-Object FullName)
if ($mkvFiles.Count -eq 0) {
    Write-Host "[警告] 未在源目录中找到任何 .mkv 文件。" -ForegroundColor Yellow
    return
}

$okCount   = 0
$skipCount = 0
$failCount = 0

foreach ($mkv in $mkvFiles) {
    $outFile = Join-Path $outDir "$($mkv.BaseName).vtt"

    if ($skipExisting -and (Test-Path -LiteralPath $outFile)) {
        Write-Host "[已存在/跳过] $($mkv.BaseName).vtt" -ForegroundColor DarkGray
        $skipCount++
        continue
    }

    Write-Host "[正在处理] $($mkv.Name)" -ForegroundColor White

    # 优先匹配指定语言轨道
    & $ffmpeg -y -i $mkv.FullName -map "0:s:m:language:$preferLang" -c:s webvtt $outFile *>$null
    if ($LASTEXITCODE -eq 0) {
        Write-Host "  -> [成功/匹配${preferLang}轨] $($mkv.BaseName).vtt" -ForegroundColor Green
        $okCount++
        continue
    }

    if (Test-Path -LiteralPath $outFile) {
        Remove-Item -LiteralPath $outFile -Force -ErrorAction SilentlyContinue
    }

    # 回退到默认第一条字幕流 (0:s:0)
    & $ffmpeg -y -i $mkv.FullName -map "0:s:0" -c:s webvtt $outFile *>$null
    if ($LASTEXITCODE -eq 0) {
        Write-Host "  -> [成功/回退默认轨] $($mkv.BaseName).vtt" -ForegroundColor Green
        $okCount++
    } else {
        if (Test-Path -LiteralPath $outFile) {
            Remove-Item -LiteralPath $outFile -Force -ErrorAction SilentlyContinue
        }
        Write-Host "  -> [跳过] $($mkv.BaseName) (无可用文本字幕流，需运行 2_whisper_vtt.bat 听写补全)" -ForegroundColor Yellow
        $failCount++
    }
}

Write-Host ""
Write-Host "[统计] 共 $($mkvFiles.Count) 个视频 | 成功 $okCount | 已存在跳过 $skipCount | 无可用字幕 $failCount" -ForegroundColor Green