<# :
@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul

title Qwen3.6-35B-A3B 场景化模型加载与预设调度器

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
    echo 请先安装 PowerShell 7: winget install --id Microsoft.PowerShell --source winget
    pause
    exit /b 1
)

set "SCRIPT_PATH=%~f0"
set "ARG_TARGET=%~1"
set "ARG_MODE=%~2"

"%PWSH%" -NoProfile -ExecutionPolicy Bypass -Command "$code = (Get-Content -LiteralPath $env:SCRIPT_PATH -Raw -Encoding UTF8) -replace '(?s).*<# ---PS--- #>'; & ([ScriptBlock]::Create($code))"

echo.
echo ==============================================================
pause
exit /b
#>

<# ---PS--- #>
[Console]::InputEncoding  = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$scriptDir    = Split-Path -Parent $env:SCRIPT_PATH
$profilesPath = Join-Path $scriptDir "profiles.json"
$lmsExe       = Join-Path $env:USERPROFILE ".lmstudio\bin\lms.exe"

if (-not (Test-Path -LiteralPath $profilesPath)) {
    Write-Host "[错误] 未找到同级场景配置文件: $profilesPath" -ForegroundColor Red
    return
}

try {
    $root = [System.IO.File]::ReadAllText($profilesPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
} catch {
    Write-Host "[错误] profiles.json 解析失败，请检查 JSON 语法: $($_.Exception.Message)" -ForegroundColor Red
    return
}

$profiles = @($root.profiles)
if ($profiles.Count -eq 0) {
    Write-Host "[错误] profiles.json 中未定义任何场景！" -ForegroundColor Red
    return
}

function Merge-LoadConfig {
    param($defaultObj, $overrideObj)
    $merged = [ordered]@{}
    if ($null -ne $defaultObj) {
        foreach ($p in $defaultObj.PSObject.Properties) {
            $merged[$p.Name] = $p.Value
        }
    }
    if ($null -ne $overrideObj) {
        foreach ($p in $overrideObj.PSObject.Properties) {
            $merged[$p.Name] = $p.Value
        }
    }
    return [PSCustomObject]$merged
}

function Show-PresetAndCopy {
    param($profileObj, [string]$clipMode)

    $inf    = $profileObj.inference
    $preset = $profileObj.preset
    $rems   = @($profileObj.reminders)

    Write-Host ""
    Write-Host "==============================================================" -ForegroundColor Cyan
    Write-Host "  场景推理参数与 Preset 预设 - $($profileObj.name)" -ForegroundColor Cyan
    Write-Host "==============================================================" -ForegroundColor Cyan

    Write-Host "`n[1] 精调推理参数（LM Studio 右侧栏 / API 请求体）" -ForegroundColor Yellow
    $paramLines = [System.Collections.Generic.List[string]]::new()
    $paramLines.Add("  思考开关 (UI)        : $($inf.thinking_ui)")
    $paramLines.Add("  reasoning_effort(API): $($inf.reasoning_effort_api)")
    $paramLines.Add("  Temperature          : $($inf.temperature)")
    $paramLines.Add("  Top P                : $($inf.top_p)")
    if ($null -ne $inf.min_p)            { $paramLines.Add("  Min P                : $($inf.min_p)") }
    if ($null -ne $inf.presence_penalty) { $paramLines.Add("  Presence Penalty     : $($inf.presence_penalty)") }
    if ($null -ne $inf.repeat_penalty)   { $paramLines.Add("  Repeat Penalty       : $($inf.repeat_penalty)") }
    $paramLines.Add("  Max Tokens           : $($inf.max_tokens)")
    $paramLines.Add("  Context Overflow     : $($inf.context_overflow)")

    foreach ($pl in $paramLines) {
        Write-Host $pl -ForegroundColor White
    }

    Write-Host "`n[2] System Prompt 预设正文 ($($preset.label))" -ForegroundColor Yellow
    Write-Host "--------------------------------------------------------------" -ForegroundColor DarkGray
    Write-Host $preset.system_prompt -ForegroundColor Green
    Write-Host "--------------------------------------------------------------" -ForegroundColor DarkGray

    if ($rems.Count -gt 0) {
        Write-Host "`n[3] 场景防坑提醒" -ForegroundColor Magenta
        foreach ($r in $rems) {
            Write-Host "  * $r" -ForegroundColor Yellow
        }
    }

    # 决定写入剪贴板的内容：默认仅复制纯净 System Prompt，可直接粘贴进 LM Studio 系统提示词框
    $clipText = if ($clipMode -eq "full") {
        $block = [System.Text.StringBuilder]::new()
        [void]$block.AppendLine("### $($profileObj.name) - 推理参数")
        foreach ($pl in $paramLines) { [void]$block.AppendLine($pl.Trim()) }
        [void]$block.AppendLine("")
        [void]$block.AppendLine("### System Prompt ($($preset.label))")
        [void]$block.AppendLine($preset.system_prompt)
        $block.ToString().TrimEnd()
    } else {
        [string]$preset.system_prompt
    }

    Write-Host ""
    try {
        Set-Clipboard -Value $clipText
        if ($clipMode -eq "full") {
            Write-Host "[剪贴板] 已复制完整推理参数 + System Prompt 到剪贴板。" -ForegroundColor Green
        } else {
            Write-Host "[剪贴板] 已复制 System Prompt 预设正文到剪贴板，可直接 Ctrl+V 粘贴到 LM Studio！" -ForegroundColor Green
        }
    } catch {
        Write-Host "[警告] 写入剪贴板失败: $($_.Exception.Message)" -ForegroundColor Yellow
    }
}

# ==================== 步骤 0：解析或交互选择场景 ====================
$selected   = $null
$presetOnly = $false

$rawArg  = [string]$env:ARG_TARGET
$rawMode = [string]$env:ARG_MODE

if ($rawMode -match '^(-p|--preset-only|p)$') {
    $presetOnly = $true
}

if (-not [string]::IsNullOrWhiteSpace($rawArg)) {
    $token = $rawArg.Trim()
    if ($token -match '^(\d+)[pP]$') {
        $presetOnly = $true
        $idx = [int]$Matches[1] - 1
        if ($idx -ge 0 -and $idx -lt $profiles.Count) { $selected = $profiles[$idx] }
    } elseif ($token -match '^\d+$') {
        $idx = [int]$token - 1
        if ($idx -ge 0 -and $idx -lt $profiles.Count) { $selected = $profiles[$idx] }
    } else {
        $selected = $profiles | Where-Object { $_.id -eq $token } | Select-Object -First 1
    }

    if ($null -eq $selected) {
        Write-Host "[错误] 未找到匹配的场景参数: $rawArg" -ForegroundColor Red
        return
    }
} else {
    Write-Host "==============================================================" -ForegroundColor Cyan
    Write-Host "   Qwen3.6-35B-A3B 场景化加载与 Preset 调度器 (最高优先权)" -ForegroundColor Cyan
    Write-Host "==============================================================" -ForegroundColor Cyan
    Write-Host "模型: $($root.model.model_key)" -ForegroundColor DarkCyan
    Write-Host ""

    for ($i = 0; $i -lt $profiles.Count; $i++) {
        $p    = $profiles[$i]
        $ld   = Merge-LoadConfig $root.defaults.load $p.load
        $vis  = if ([bool]$ld.disable_vision_mmproj) { "关视觉" } else { "含视觉" }
        $num  = $i + 1
        Write-Host ("  [{0}] {1}" -f $num, $p.name) -ForegroundColor White
        Write-Host ("      ID: {0} | ctx={1} | batch={2} | KV={3} | {4} | 思考={5}" -f `
            $p.id, $ld.context_length, $ld.eval_batch_size, $ld.kv_cache_quant_k, $vis, $p.inference.thinking_ui) -ForegroundColor DarkGray
    }

    Write-Host ""
    Write-Host "提示：输入 1~$($profiles.Count) 执行加载并复制预设；输入 编号p（如 2p）仅输出并复制预设不重载模型；输入 q 退出。" -ForegroundColor DarkYellow

    while ($null -eq $selected) {
        $choice = (Read-Host "`n请选择场景").Trim()
        if ($choice -match '^[qQ]$') {
            Write-Host "已取消。" -ForegroundColor Gray
            return
        }
        if ($choice -match '^(\d+)[pP]$') {
            $idx = [int]$Matches[1] - 1
            if ($idx -ge 0 -and $idx -lt $profiles.Count) {
                $selected   = $profiles[$idx]
                $presetOnly = $true
            }
        } elseif ($choice -match '^\d+$') {
            $idx = [int]$choice - 1
            if ($idx -ge 0 -and $idx -lt $profiles.Count) {
                $selected = $profiles[$idx]
            }
        } else {
            $selected = $profiles | Where-Object { $_.id -eq $choice } | Select-Object -First 1
        }

        if ($null -eq $selected) {
            Write-Host "[提示] 无效输入，请输入 1~$($profiles.Count)、编号p 或场景 ID。" -ForegroundColor Yellow
        }
    }
}

$clipMode = if ($root.clipboard_mode) { [string]$root.clipboard_mode } else { "prompt" }

# 仅输出并复制 Preset（免重载快捷分支）
if ($presetOnly) {
    Write-Host "`n[免重载模式] 跳过模型加载，直接输出并复制预设。" -ForegroundColor DarkCyan
    Show-PresetAndCopy -profileObj $selected -clipMode $clipMode
    return
}

# ==================== 正式加载流程 ====================
if (-not (Test-Path -LiteralPath $lmsExe)) {
    Write-Host "[错误] 未找到 LM Studio CLI: $lmsExe" -ForegroundColor Red
    return
}

$modelCfg = $root.model
$load     = Merge-LoadConfig $root.defaults.load $selected.load

Write-Host ""
Write-Host "[已选场景] $($selected.name)" -ForegroundColor Cyan
Write-Host "[场景要点] $($selected.summary)" -ForegroundColor DarkCyan
Write-Host ""

# ==================== 步骤 1：全量覆写底层模型默认配置 JSON ====================
if (-not [string]::IsNullOrWhiteSpace($modelCfg.model_relative_path)) {
    $relWinPath   = ($modelCfg.model_relative_path -replace '/', '\').TrimStart('\')
    $cfgRoot      = Join-Path $env:USERPROFILE ".lmstudio\.internal\user-concrete-model-default-config"
    $targetCfg    = Join-Path $cfgRoot "$relWinPath.json"
    $targetCfgDir = Split-Path -Parent $targetCfg

    if (-not (Test-Path -LiteralPath $targetCfgDir)) {
        [void][System.IO.Directory]::CreateDirectory($targetCfgDir)
    }

    $bakPath = "$targetCfg.bak"
    if ((Test-Path -LiteralPath $targetCfg) -and -not (Test-Path -LiteralPath $bakPath)) {
        Copy-Item -LiteralPath $targetCfg -Destination $bakPath -Force
        Write-Host "[备份] 已保存原始底层配置至: $bakPath" -ForegroundColor DarkGray
    }

    $fields = [System.Collections.Generic.List[object]]::new()
    $fields.Add([ordered]@{ key = "llm.load.contextLength"; value = [int]$load.context_length })
    $fields.Add([ordered]@{ key = "llm.load.numParallelSessions"; value = [int]$load.parallel })

    # 仅在非 auto 时写入固定 GPU 比例；保持 auto 让 common_fit_params 自动贴合 12GB 显存防溢出共享内存
    $gpuVal = $load.gpu_offload
    if ($null -ne $gpuVal -and "$gpuVal" -ne "auto" -and "$gpuVal" -ne "") {
        $ratio = switch ("$gpuVal".ToLower()) {
            "max" { 1.0 }
            "off" { 0.0 }
            default { [double]$gpuVal }
        }
        $fields.Add([ordered]@{ key = "llm.load.llama.acceleration.offloadRatio"; value = $ratio })
    }

    if ($null -ne $load.flash_attention) {
        $fields.Add([ordered]@{ key = "llm.load.llama.flashAttention"; value = [bool]$load.flash_attention })
    }
    if ($null -ne $load.offload_kv_cache_to_gpu) {
        $fields.Add([ordered]@{ key = "llm.load.offloadKVCacheToGpu"; value = [bool]$load.offload_kv_cache_to_gpu })
    }
    if ($null -ne $load.cpu_threads -and [int]$load.cpu_threads -gt 0) {
        $fields.Add([ordered]@{ key = "llm.load.llama.cpuThreadPoolSize"; value = [int]$load.cpu_threads })
    }
    if ($null -ne $load.eval_batch_size -and [int]$load.eval_batch_size -gt 0) {
        $fields.Add([ordered]@{ key = "llm.load.llama.evalBatchSize"; value = [int]$load.eval_batch_size })
    }
    if ($null -ne $load.num_cpu_expert_layers_ratio) {
        $fields.Add([ordered]@{ key = "llm.load.numCpuExpertLayersRatio"; value = [double]$load.num_cpu_expert_layers_ratio })
    }

    $kQuant = [string]$load.kv_cache_quant_k
    if (-not [string]::IsNullOrWhiteSpace($kQuant)) {
        $fields.Add([ordered]@{
            key   = "llm.load.llama.kCacheQuantizationType"
            value = [ordered]@{ checked = $true; value = $kQuant }
        })
    } else {
        $fields.Add([ordered]@{
            key   = "llm.load.llama.kCacheQuantizationType"
            value = [ordered]@{ checked = $false; value = "f16" }
        })
    }

    $vQuant = [string]$load.kv_cache_quant_v
    if (-not [string]::IsNullOrWhiteSpace($vQuant)) {
        $fields.Add([ordered]@{
            key   = "llm.load.llama.vCacheQuantizationType"
            value = [ordered]@{ checked = $true; value = $vQuant }
        })
    } else {
        $fields.Add([ordered]@{
            key   = "llm.load.llama.vCacheQuantizationType"
            value = [ordered]@{ checked = $false; value = "f16" }
        })
    }

    $defaultCfgObj = [ordered]@{
        preset    = ""
        operation = [ordered]@{ fields = @() }
        load      = [ordered]@{ fields = @($fields.ToArray()) }
    }

    $cfgJson = $defaultCfgObj | ConvertTo-Json -Depth 10 -EscapeHandling Default
    [System.IO.File]::WriteAllText($targetCfg, $cfgJson, $utf8NoBom)
    Write-Host "[1/5] 已全量覆写底层默认配置 (清空旧 Preset 与残留层数锁定)" -ForegroundColor Green
}

# ==================== 步骤 2：按场景切换视觉权重 (mmproj) ====================
$mmprojDisabledByUs = @()
if (-not [string]::IsNullOrWhiteSpace($modelCfg.model_dir) -and (Test-Path -LiteralPath $modelCfg.model_dir)) {
    if ([bool]$load.disable_vision_mmproj) {
        $mmFiles = @(Get-ChildItem -LiteralPath $modelCfg.model_dir -Filter "*mmproj*.gguf" -File)
        foreach ($mf in $mmFiles) {
            $dst = "$($mf.FullName).disabled"
            Move-Item -LiteralPath $mf.FullName -Destination $dst -Force
            $mmprojDisabledByUs += @{ Src = $mf.FullName; Dst = $dst }
            Write-Host "[2/5] 已屏蔽视觉权重释放约 858MB 显存: $($mf.Name) -> .disabled" -ForegroundColor Yellow
        }
        if ($mmFiles.Count -eq 0) {
            Write-Host "[2/5] 视觉权重已处于屏蔽状态 (.disabled)" -ForegroundColor DarkCyan
        }
    } else {
        $disFiles = @(Get-ChildItem -LiteralPath $modelCfg.model_dir -Filter "*mmproj*.gguf.disabled" -File)
        foreach ($df in $disFiles) {
            $orig = $df.FullName -replace '\.disabled$', ''
            Move-Item -LiteralPath $df.FullName -Destination $orig -Force
            Write-Host "[2/5] 已恢复视觉权重供多模态使用: $(Split-Path -Leaf $orig)" -ForegroundColor DarkCyan
        }
        if ($disFiles.Count -eq 0) {
            Write-Host "[2/5] 视觉权重正常就绪" -ForegroundColor Green
        }
    }
}

# ==================== 步骤 3：确保 LM Studio Server 在线 ====================
$serverUrl = if ($modelCfg.server_url) { ([string]$modelCfg.server_url).TrimEnd('/') } else { "http://127.0.0.1:1234" }
$serverUp  = $false
try {
    [void](Invoke-RestMethod -Uri "$serverUrl/api/v1/models" -Method Get -TimeoutSec 3)
    $serverUp = $true
} catch {
    $serverUp = $false
}

if (-not $serverUp) {
    Write-Host "[3/5] 检测到本地服务未启动，正在启动 lms server..." -ForegroundColor Yellow
    & $lmsExe server start
    Start-Sleep -Seconds 2
} else {
    Write-Host "[3/5] LM Studio 服务运行正常 ($serverUrl)" -ForegroundColor Green
}

# ==================== 步骤 4：卸载旧 LLM 实例 ====================
Write-Host "[4/5] 检查并清理已加载的 LLM 实例..." -ForegroundColor Cyan
$psRaw = (& $lmsExe ps --json) -join "`n"
$loadedItems = @()
if (-not [string]::IsNullOrWhiteSpace($psRaw)) {
    try { $loadedItems = @($psRaw | ConvertFrom-Json) } catch { $loadedItems = @() }
}

foreach ($inst in $loadedItems) {
    if ($inst.type -ne "llm") { continue }
    $shouldUnload = ([bool]$modelCfg.unload_other_llms) -or ($inst.modelKey -eq $modelCfg.model_key) -or ($inst.identifier -eq $modelCfg.identifier)
    if ($shouldUnload) {
        $targetId = if ($inst.identifier) { $inst.identifier } else { $inst.modelKey }
        Write-Host "  -> 卸载旧实例: $targetId" -ForegroundColor DarkYellow
        & $lmsExe unload $targetId | Out-Null
    }
}

# ==================== 步骤 5：以最高优先权 CLI 参数加载模型 ====================
$cliArgs = [System.Collections.Generic.List[string]]::new()
$cliArgs.Add("load")
$cliArgs.Add([string]$modelCfg.model_key)
$cliArgs.Add("--context-length"); $cliArgs.Add([string]$load.context_length)
$cliArgs.Add("--parallel");       $cliArgs.Add([string]$load.parallel)

if ($null -ne $load.gpu_offload -and "$($load.gpu_offload)" -ne "auto" -and "$($load.gpu_offload)" -ne "") {
    $cliArgs.Add("--gpu")
    $cliArgs.Add([string]$load.gpu_offload)
}

if (-not [string]::IsNullOrWhiteSpace($modelCfg.identifier)) {
    $cliArgs.Add("--identifier")
    $cliArgs.Add([string]$modelCfg.identifier)
}

if ($null -ne $load.ttl_seconds -and [int]$load.ttl_seconds -gt 0) {
    $cliArgs.Add("--ttl")
    $cliArgs.Add([string]$load.ttl_seconds)
}

if ($null -ne $load.mtp_enabled) {
    if ([bool]$load.mtp_enabled) {
        $cliArgs.Add("--speculative-draft-mtp")
        if ($null -ne $load.mtp_max_tokens) {
            $cliArgs.Add("--speculative-draft-max-tokens"); $cliArgs.Add([string]$load.mtp_max_tokens)
        }
        if ($null -ne $load.mtp_min_tokens) {
            $cliArgs.Add("--speculative-draft-min-tokens"); $cliArgs.Add([string]$load.mtp_min_tokens)
        }
        if ($null -ne $load.mtp_min_continue_probability) {
            $cliArgs.Add("--speculative-draft-min-continue-probability"); $cliArgs.Add([string]$load.mtp_min_continue_probability)
        }
    } else {
        $cliArgs.Add("--no-speculative-draft-mtp")
    }
}

$cliArgs.Add("-y")

Write-Host "[5/5] 正在以最高优先权参数加载模型..." -ForegroundColor Cyan
Write-Host "  命令: lms $($cliArgs -join ' ')" -ForegroundColor DarkGray
Write-Host ""

& $lmsExe @cliArgs
$exitCode = $LASTEXITCODE

# 若因 LM Studio 缓存未刷新导致屏蔽 mmproj 报错，自动恢复 mmproj 并兜底重试一次
if ($exitCode -ne 0 -and $mmprojDisabledByUs.Count -gt 0) {
    Write-Host "`n[自动回滚] 屏蔽 mmproj 触发 LM Studio 索引缓存报错，正在恢复视觉文件并兜底重试加载..." -ForegroundColor Yellow
    foreach ($m in $mmprojDisabledByUs) {
        if (Test-Path -LiteralPath $m.Dst) {
            Move-Item -LiteralPath $m.Dst -Destination $m.Src -Force
        }
    }
    & $lmsExe @cliArgs
    $exitCode = $LASTEXITCODE
    if ($exitCode -eq 0) {
        Write-Host "[提示] 兜底加载成功！若需彻底生效屏蔽视觉以腾出 858MB 显存，请完全重启一次 LM Studio 刷新模型索引。" -ForegroundColor Yellow
    }
}

if ($exitCode -ne 0) {
    Write-Host "`n[失败] lms load 返回异常退出码: $exitCode，请检查上方报错日志。" -ForegroundColor Red
    return
}

# ==================== 闭环校验：核对实载参数与底层日志 ====================
Write-Host "`n==================== 实载参数核验 ====================" -ForegroundColor Green
$afterRaw  = (& $lmsExe ps --json) -join "`n"
$afterList = @($afterRaw | ConvertFrom-Json)
$loadedNow = $afterList | Where-Object { $_.modelKey -eq $modelCfg.model_key -or $_.identifier -eq $modelCfg.identifier } | Select-Object -First 1

if ($loadedNow) {
    Write-Host ("  标识符       : {0}" -f $loadedNow.identifier) -ForegroundColor Gray
    Write-Host ("  实际上下文   : {0} (设定: {1})" -f $loadedNow.contextLength, $load.context_length) -ForegroundColor Gray
    Write-Host ("  实际并发槽位 : {0} (设定: {1})" -f $loadedNow.parallel, $load.parallel) -ForegroundColor Gray
    Write-Host ("  视觉模块状态 : {0}" -f $loadedNow.vision) -ForegroundColor Gray
}

$logDir    = Join-Path $env:USERPROFILE ".lmstudio\server-logs"
$latestLog = Get-ChildItem -LiteralPath $logDir -Recurse -File -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1

if ($latestLog) {
    Write-Host "`n[底层 llama-server 实测启动日志摘要]" -ForegroundColor DarkCyan
    $tailLines = Get-Content -LiteralPath $latestLog.FullName -Tail 80 -Encoding UTF8 -ErrorAction SilentlyContinue
    $matched   = $tailLines | Select-String -Pattern "common_fit_params|offload|n_threads|n_slots|n_ctx_slot|kv_unified|speculative|multimodal|model loaded"
    foreach ($line in $matched) {
        Write-Host "  $($line.Line.Trim())" -ForegroundColor DarkGray
    }
}

# ==================== 输出推理参数、防坑提醒并复制预设 ====================
Show-PresetAndCopy -profileObj $selected -clipMode $clipMode