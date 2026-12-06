<# :
@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul

echo ==============================================================
echo   [2/3] Whisper 缺失字幕听写补全工具 (读取 config.json)
echo ==============================================================
echo.
echo [提示] 每完成一集自动落盘，支持随时中断与断点续传。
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
    pause
    exit /b 1
)

set "SCRIPT_PATH=%~f0"
"%PWSH%" -NoProfile -ExecutionPolicy Bypass -Command "$code = (Get-Content -LiteralPath $env:SCRIPT_PATH -Raw -Encoding UTF8) -replace '(?s).*<# ---PS--- #>'; & ([ScriptBlock]::Create($code))"

echo.
echo ==============================================================
echo [结束] Whisper 听写补全流程结束
echo ==============================================================
pause
exit /b
#>

<# ---PS--- #>
[Console]::InputEncoding  = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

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
    Write-Host "[错误] config.json 解析失败: $($_.Exception.Message)" -ForegroundColor Red
    return
}

$whisperExe = Resolve-ConfigPath $cfg.paths.whisper $scriptDir
$srcDir     = Resolve-ConfigPath $cfg.paths.video_dir $scriptDir
$outDir     = Resolve-ConfigPath $cfg.paths.raw_vtt_dir $scriptDir
$lmsExe     = if (-not [string]::IsNullOrWhiteSpace($cfg.paths.lms)) {
    Resolve-ConfigPath $cfg.paths.lms $scriptDir
} else {
    Join-Path $env:USERPROFILE ".lmstudio\bin\lms.exe"
}

$model        = if ($cfg.whisper.model)         { [string]$cfg.whisper.model }         else { "large-v3-turbo" }
$lang         = if ($cfg.whisper.language)      { [string]$cfg.whisper.language }      else { "en" }
$filesPerRun  = if ($cfg.whisper.files_per_run) { [int]$cfg.whisper.files_per_run }    else { 10 }
$extraArgs    = if ($cfg.whisper.extra_args)    { @($cfg.whisper.extra_args) }         else { @("--standard", "--compute_type", "float16") }
$autoUnloadLm = if ($null -ne $cfg.whisper.auto_unload_lm) { [bool]$cfg.whisper.auto_unload_lm } else { $true }

# 可选：注入 HF 镜像或代理（首次下载模型时生效）
if (-not [string]::IsNullOrWhiteSpace($cfg.whisper.hf_endpoint)) {
    $env:HF_ENDPOINT = [string]$cfg.whisper.hf_endpoint
    Write-Host "[网络] HF_ENDPOINT = $($env:HF_ENDPOINT)" -ForegroundColor DarkCyan
}
if (-not [string]::IsNullOrWhiteSpace($cfg.whisper.proxy)) {
    $env:HTTP_PROXY  = [string]$cfg.whisper.proxy
    $env:HTTPS_PROXY = [string]$cfg.whisper.proxy
    Write-Host "[网络] PROXY = $($env:HTTPS_PROXY)" -ForegroundColor DarkCyan
}

if (-not (Test-Path -LiteralPath $whisperExe)) {
    Write-Host "[错误] 找不到 faster-whisper-xxl: $whisperExe" -ForegroundColor Red
    return
}
if (-not (Test-Path -LiteralPath $srcDir)) {
    Write-Host "[错误] 视频源目录不存在: $srcDir" -ForegroundColor Red
    return
}
if (-not (Test-Path -LiteralPath $outDir)) {
    [void][System.IO.Directory]::CreateDirectory($outDir)
}

$missingFiles = @(
    Get-ChildItem -LiteralPath $srcDir -Filter "*.mkv" -Recurse -File |
    Sort-Object FullName |
    Where-Object { -not (Test-Path -LiteralPath (Join-Path $outDir "$($_.BaseName).vtt")) }
)

Write-Host "[配置] 模型: $model | 语言: $lang | 附加参数: $($extraArgs -join ' ')" -ForegroundColor DarkCyan
Write-Host "[输出] $outDir" -ForegroundColor Cyan
Write-Host "[扫描] 发现 $($missingFiles.Count) 个缺失字幕的 .mkv 文件" -ForegroundColor Cyan

if ($missingFiles.Count -eq 0) {
    Write-Host "[完成] 所有视频均已有对应 .vtt，无需听写。" -ForegroundColor Green
    return
}

# 听写前自动卸载 LM Studio 中占显存的大模型
if ($autoUnloadLm -and (Test-Path -LiteralPath $lmsExe)) {
    try {
        $psRaw = (& $lmsExe ps --json 2>$null) -join "`n"
        if (-not [string]::IsNullOrWhiteSpace($psRaw)) {
            $loadedLlms = @($psRaw | ConvertFrom-Json | Where-Object { $_.type -eq "llm" })
            foreach ($inst in $loadedLlms) {
                $tid = if ($inst.identifier) { $inst.identifier } else { $inst.modelKey }
                Write-Host "[显存清理] 卸载 LM Studio 模型以腾出显存: $tid" -ForegroundColor Yellow
                & $lmsExe unload $tid 2>$null | Out-Null
            }
        }
    } catch {
        # LM Studio 未启动时静默跳过
    }
}

$promptTerms = [System.Collections.Generic.List[string]]::new()
if ($null -ne $cfg.glossary) {
    foreach ($prop in $cfg.glossary.PSObject.Properties) {
        $promptTerms.Add($prop.Name)
    }
}
$initialPrompt = ""
if ($promptTerms.Count -gt 0) {
    $joined = $promptTerms -join ", "
    if ($joined.Length -gt 600) { $joined = $joined.Substring(0, 600) }
    $initialPrompt = "Dialogue featuring: $joined."
    Write-Host "[词表] 已注入 $($promptTerms.Count) 个专有名词作为听写提示" -ForegroundColor DarkCyan
}
Write-Host ""

$globalSw = [System.Diagnostics.Stopwatch]::StartNew()
$total    = $missingFiles.Count
$groupNum = 0
$totalGrp = [Math]::Ceiling($total / $filesPerRun)

for ($i = 0; $i -lt $total; $i += $filesPerRun) {
    $groupNum++
    $end   = [Math]::Min($i + $filesPerRun - 1, $total - 1)
    $chunk = @($missingFiles[$i..$end])
    $paths = @($chunk | ForEach-Object { $_.FullName })

    Write-Host "--------------------------------------------------------------" -ForegroundColor DarkGray
    Write-Host "[批次 $groupNum/$totalGrp] 正在听写第 $($i + 1) ~ $($end + 1) / $total 集..." -ForegroundColor Yellow
    foreach ($c in $chunk) { Write-Host "  - $($c.Name)" -ForegroundColor Gray }

    # 临时 UTF-8 文件清单传参，规避特殊字符与命令行超长问题
    $listFile = Join-Path $env:TEMP "whisper_batch_${PID}_${groupNum}.txt"
    [System.IO.File]::WriteAllLines($listFile, [string[]]$paths, $utf8NoBom)

    $cliArgs = [System.Collections.Generic.List[string]]::new()
    $cliArgs.Add($listFile)
    $cliArgs.Add("--model");         $cliArgs.Add($model)
    $cliArgs.Add("--language");      $cliArgs.Add($lang)
    $cliArgs.Add("--output_format"); $cliArgs.Add("vtt")
    $cliArgs.Add("--output_dir");    $cliArgs.Add($outDir)

    if (-not [string]::IsNullOrWhiteSpace($initialPrompt)) {
        $cliArgs.Add("--initial_prompt")
        $cliArgs.Add($initialPrompt)
    }
    foreach ($ea in $extraArgs) {
        if (-not [string]::IsNullOrWhiteSpace($ea)) { $cliArgs.Add([string]$ea) }
    }

    $grpSw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        & $whisperExe @cliArgs
        $exitCode = $LASTEXITCODE
    } finally {
        Remove-Item -LiteralPath $listFile -Force -ErrorAction SilentlyContinue
    }
    $grpSw.Stop()

    $createdVtt = @($chunk | Where-Object { Test-Path -LiteralPath (Join-Path $outDir "$($_.BaseName).vtt") }).Count
    $createdSrt = @($chunk | Where-Object { Test-Path -LiteralPath (Join-Path $outDir "$($_.BaseName).srt") }).Count

    if ($exitCode -ne 0 -or $createdVtt -eq 0) {
        Write-Host "[中止] 批次 $groupNum 异常退出 (ExitCode=$exitCode) 或生成 0 个 .vtt（检测到 .srt: $createdSrt 个）。" -ForegroundColor Red
        Write-Host "       请查看上方 faster-whisper-xxl 的具体报错后处理。" -ForegroundColor Yellow
        break
    }

    Write-Host "[批次 $groupNum/$totalGrp 完成] 生成 $createdVtt/$($chunk.Count) 个 .vtt | 用时 $([Math]::Round($grpSw.Elapsed.TotalSeconds, 1))s" -ForegroundColor Green
}

$globalSw.Stop()
$finalMissing = @($missingFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $outDir "$($_.BaseName).vtt")) }).Count
$finalDone    = $total - $finalMissing

Write-Host ""
Write-Host "[总计] 成功补全 $finalDone/$total 集，剩余未生成 $finalMissing 集，总耗时 $([Math]::Round($globalSw.Elapsed.TotalMinutes, 1)) 分钟。" -ForegroundColor Green