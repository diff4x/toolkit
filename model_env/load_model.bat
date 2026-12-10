<# :
@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul

title Qwen4-35B-A3B 场景化加载与 Preset 调度器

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
set "ARG_1=%~1"
set "ARG_2=%~2"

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

$modelCfg = $root.model
$profiles = @($root.profiles)
if ($null -eq $modelCfg -or $profiles.Count -eq 0) {
    Write-Host "[错误] profiles.json 中缺少 model 或 profiles 定义！" -ForegroundColor Red
    return
}

$modelTag = if ($modelCfg.id) { [string]$modelCfg.id } else { "qwen4" }

# ==================== 工具函数 ====================
function Merge-LoadConfig {
    param($defaultObj, $overrideObj)
    $merged = [ordered]@{}
    if ($null -ne $defaultObj) {
        foreach ($p in $defaultObj.PSObject.Properties) { $merged[$p.Name] = $p.Value }
    }
    if ($null -ne $overrideObj) {
        foreach ($p in $overrideObj.PSObject.Properties) { $merged[$p.Name] = $p.Value }
    }
    return [PSCustomObject]$merged
}

function Get-ModelFileStatus {
    param($modelObj)
    $dir = [string]$modelObj.model_dir
    if ([string]::IsNullOrWhiteSpace($dir) -or -not (Test-Path -LiteralPath $dir)) {
        return @{ Ready = $false; Label = "目录不存在"; Color = "Red"; MissingShards = @($dir) }
    }

    $leaf = Split-Path -Leaf ([string]$modelObj.model_relative_path)
    $mainFile = Join-Path $dir $leaf
    if (-not (Test-Path -LiteralPath $mainFile)) {
        return @{ Ready = $false; Label = "主GGUF缺失"; Color = "Red"; MissingShards = @($leaf) }
    }

    if ($leaf -match '^(.*)-(\d{5})-of-(\d{5})\.gguf$') {
        $prefix  = $Matches[1]
        $total   = [int]$Matches[3]
        $missing = [System.Collections.Generic.List[string]]::new()
        for ($n = 1; $n -le $total; $n++) {
            $shardName = "{0}-{1:D5}-of-{2:D5}.gguf" -f $prefix, $n, $total
            if (-not (Test-Path -LiteralPath (Join-Path $dir $shardName))) {
                $missing.Add($shardName)
            }
        }
        if ($missing.Count -gt 0) {
            return @{ Ready = $false; Label = "缺分片($($missing.Count)/$total)"; Color = "Red"; MissingShards = @($missing.ToArray()) }
        }
    }

    $mmActive = @(Get-ChildItem -LiteralPath $dir -Filter "*mmproj*.gguf" -File -ErrorAction SilentlyContinue)
    $mmDis    = @(Get-ChildItem -LiteralPath $dir -Filter "*mmproj*.gguf.disabled" -File -ErrorAction SilentlyContinue)
    $visTag   = if ($mmActive.Count -gt 0) { "含mmproj" } elseif ($mmDis.Count -gt 0) { "mmproj已屏蔽" } else { "纯文本/无mmproj" }

    return @{ Ready = $true; Label = "就绪 | $visTag"; Color = "Green"; MissingShards = @() }
}

function Resolve-ProfileChoice {
    param([string]$token, [object[]]$profileList)
    if ([string]::IsNullOrWhiteSpace($token)) { return $null }
    $t     = $token.Trim()
    $pOnly = $false
    $found = $null

    if ($t -match '^(\d+)[pP]$') {
        $pOnly = $true
        $idx   = [int]$Matches[1] - 1
        if ($idx -ge 0 -and $idx -lt $profileList.Count) { $found = $profileList[$idx] }
    } elseif ($t -match '^([a-zA-Z0-9_-]+):[pP]$') {
        $pOnly = $true
        $idKey = $Matches[1]
        $found = $profileList | Where-Object { $_.id -ieq $idKey } | Select-Object -First 1
    } elseif ($t -match '^\d+$') {
        $idx = [int]$t - 1
        if ($idx -ge 0 -and $idx -lt $profileList.Count) { $found = $profileList[$idx] }
    } else {
        $found = $profileList | Where-Object { $_.id -ieq $t } | Select-Object -First 1
    }

    if ($null -eq $found) { return $null }
    return @{ Profile = $found; PresetOnly = $pOnly }
}

function Resolve-LmsIndexedModel {
    param([string]$lmsPath, $modelObj)

    $result = @{
        ModelKey     = [string]$modelObj.model_key
        RelativePath = [string]$modelObj.model_relative_path
        AutoMatched  = $false
    }

    if (-not (Test-Path -LiteralPath $lmsPath)) { return $result }
    $lsRaw = (& $lmsPath ls --llm --json 2>$null) -join "`n"
    if ([string]::IsNullOrWhiteSpace($lsRaw)) { return $result }

    try { $items = @($lsRaw | ConvertFrom-Json) } catch { return $result }
    if ($items.Count -eq 0) { return $result }

    $hit = $items | Where-Object { $_.modelKey -eq $result.ModelKey } | Select-Object -First 1

    if ($null -eq $hit -and -not [string]::IsNullOrWhiteSpace($result.RelativePath)) {
        $normTarget = ($result.RelativePath -replace '\\', '/').TrimStart('/').ToLowerInvariant()
        $hit = $items | Where-Object {
            $_.path -and (($_.path -replace '\\', '/').TrimStart('/').ToLowerInvariant() -eq $normTarget)
        } | Select-Object -First 1

        if ($null -eq $hit) {
            $leafStem  = ([System.IO.Path]::GetFileNameWithoutExtension($normTarget) -replace '-\d{5}-of-\d{5}$', '')
            $parentDir = (Split-Path -Parent $normTarget) -replace '\\', '/'
            $hit = $items | Where-Object {
                $p = if ($_.path) { ($_.path -replace '\\', '/').ToLowerInvariant() } else { "" }
                ($p -like "*$leafStem*") -or ($parentDir -and $p -like "*$parentDir*")
            } | Select-Object -First 1
        }
    }

    if ($null -ne $hit) {
        $newKey  = if ($hit.modelKey) { [string]$hit.modelKey } else { $result.ModelKey }
        $newPath = if ($hit.path)     { [string]$hit.path }     else { $result.RelativePath }
        if ($newKey -ne $result.ModelKey -or $newPath -ne $result.RelativePath) {
            $result.AutoMatched = $true
        }
        $result.ModelKey     = $newKey
        $result.RelativePath = $newPath
    }

    return $result
}

function Build-OperationFields {
    param($profileObj)

    $inf    = $profileObj.inference
    $preset = $profileObj.preset
    $op     = [System.Collections.Generic.List[object]]::new()

    if ($null -ne $preset -and -not [string]::IsNullOrWhiteSpace($preset.system_prompt)) {
        $op.Add([ordered]@{ key = "llm.prediction.systemPrompt"; value = [string]$preset.system_prompt })
    }
    if ($null -ne $inf.temperature) {
        $op.Add([ordered]@{ key = "llm.prediction.temperature"; value = [double]$inf.temperature })
    }
    if ($null -ne $inf.top_p) {
        $op.Add([ordered]@{
            key   = "llm.prediction.topPSampling"
            value = [ordered]@{ checked = $true; value = [double]$inf.top_p }
        })
    }
    if ($null -ne $inf.top_k) {
        $op.Add([ordered]@{ key = "llm.prediction.topKSampling"; value = [int]$inf.top_k })
    }
    if ($null -ne $inf.min_p) {
        $op.Add([ordered]@{
            key   = "llm.prediction.minPSampling"
            value = [ordered]@{ checked = $true; value = [double]$inf.min_p }
        })
    } else {
        $op.Add([ordered]@{
            key   = "llm.prediction.minPSampling"
            value = [ordered]@{ checked = $false; value = 0.05 }
        })
    }
    if ($null -ne $inf.repeat_penalty) {
        $op.Add([ordered]@{
            key   = "llm.prediction.repeatPenalty"
            value = [ordered]@{ checked = $true; value = [double]$inf.repeat_penalty }
        })
    } else {
        $op.Add([ordered]@{
            key   = "llm.prediction.repeatPenalty"
            value = [ordered]@{ checked = $false; value = 1.1 }
        })
    }

    # 显式取消勾选回复长度上限，防止触发 UI 2048 校验报红与长思考截断
    $op.Add([ordered]@{
        key   = "llm.prediction.maxPredictedTokens"
        value = [ordered]@{ checked = $false; value = 2048 }
    })

    if ($inf.context_overflow -match 'Rolling Window|rollingWindow') {
        $op.Add([ordered]@{ key = "llm.prediction.contextOverflowPolicy"; value = "rollingWindow" })
    }

    return @($op.ToArray())
}

function Write-LmPresetFile {
    param([string]$mTag, $profileObj, [object[]]$opFields)

    $presetDir = Join-Path $env:USERPROFILE ".lmstudio\config-presets"
    if (-not (Test-Path -LiteralPath $presetDir)) {
        [void][System.IO.Directory]::CreateDirectory($presetDir)
    }

    $presetName = "auto-$mTag-$($profileObj.id)"
    $presetPath = Join-Path $presetDir "$presetName.preset.json"
    $presetObj  = [ordered]@{
        identifier = "@local:$presetName"
        name       = $presetName
        changed    = $false
        operation  = [ordered]@{ fields = @($opFields) }
        load       = [ordered]@{ fields = @() }
    }

    $jsonText = $presetObj | ConvertTo-Json -Depth 10 -EscapeHandling Default
    [System.IO.File]::WriteAllText($presetPath, $jsonText, $utf8NoBom)
    return $presetName
}

function Show-PresetAndCopy {
    param($profileObj, [string]$clipMode, [string]$savedPresetName)

    $inf    = $profileObj.inference
    $preset = $profileObj.preset
    $rems   = @($profileObj.reminders)

    Write-Host ""
    Write-Host "==============================================================" -ForegroundColor Cyan
    Write-Host "  场景推理参数与 Preset 预设 - $($profileObj.name)" -ForegroundColor Cyan
    Write-Host "==============================================================" -ForegroundColor Cyan

    Write-Host "`n[1] 已写入 LM Studio 默认推理参数（新建聊天选模型即自动生效）" -ForegroundColor Yellow
    $paramLines = [System.Collections.Generic.List[string]]::new()
    $paramLines.Add("  思考开关 (UI手核)    : $($inf.thinking_ui)")
    $paramLines.Add("  reasoning_effort(API): $($inf.reasoning_effort_api)")
    $paramLines.Add("  Temperature          : $($inf.temperature)")
    $paramLines.Add("  Top P                : $($inf.top_p)")
    if ($null -ne $inf.top_k)            { $paramLines.Add("  Top K                : $($inf.top_k)") }
    if ($null -ne $inf.min_p)            { $paramLines.Add("  Min P                : $($inf.min_p)") }
    if ($null -ne $inf.presence_penalty) { $paramLines.Add("  Presence Penalty(API): $($inf.presence_penalty)") }
    if ($null -ne $inf.repeat_penalty)   { $paramLines.Add("  Repeat Penalty       : $($inf.repeat_penalty)") }
    $paramLines.Add("  回复长度上限 (UI)    : 不限制 (已取消勾选；API 参考 $($inf.max_tokens))")
    $paramLines.Add("  Context Overflow     : $($inf.context_overflow)")

    foreach ($pl in $paramLines) { Write-Host $pl -ForegroundColor White }

    Write-Host "`n[2] 切回 LM Studio 聊天窗操作提示" -ForegroundColor Green
    Write-Host "  * 方式 A（推荐）：在 LM Studio 中按 Ctrl+N 新建聊天 -> 点顶部模型栏选择已加载的 Qwen4，参数与提示词会自动带入。" -ForegroundColor Green
    if (-not [string]::IsNullOrWhiteSpace($savedPresetName)) {
        Write-Host "  * 方式 B（旧聊天内切换）：在右侧栏顶部 Preset 下拉框直接选择 [$savedPresetName] 即可一键套用。" -ForegroundColor Green
    }
    Write-Host "  * 思考开关（Thinking）按上方指示在聊天栏确认一眼即可。" -ForegroundColor DarkGreen

    Write-Host "`n[3] System Prompt 预设正文 ($($preset.label))" -ForegroundColor Yellow
    Write-Host "--------------------------------------------------------------" -ForegroundColor DarkGray
    Write-Host $preset.system_prompt -ForegroundColor Green
    Write-Host "--------------------------------------------------------------" -ForegroundColor DarkGray

    if ($rems.Count -gt 0) {
        Write-Host "`n[4] 场景防坑提醒" -ForegroundColor Magenta
        foreach ($r in $rems) { Write-Host "  * $r" -ForegroundColor Yellow }
    }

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
            Write-Host "[剪贴板] 同时已备份完整参数 + System Prompt 到剪贴板。" -ForegroundColor DarkCyan
        } else {
            Write-Host "[剪贴板] 同时已备份 System Prompt 到剪贴板（一般无需再手动粘贴）。" -ForegroundColor DarkCyan
        }
    } catch {
        Write-Host "[警告] 写入剪贴板失败: $($_.Exception.Message)" -ForegroundColor Yellow
    }
}

# ==================== 步骤 0：解析或交互选择场景 ====================
$selected   = $null
$presetOnly = $false

$rawArg  = [string]$env:ARG_1
$rawMode = [string]$env:ARG_2

# 兼容误输入旧双模前缀（如 load_model.bat qwen4 code）
if ($rawArg -ieq $modelTag -and -not [string]::IsNullOrWhiteSpace($rawMode)) {
    $rawArg  = $rawMode
    $rawMode = ""
}
if ($rawMode -match '^(-p|--preset-only|p)$') {
    $presetOnly = $true
}

if (-not [string]::IsNullOrWhiteSpace($rawArg)) {
    $pRes = Resolve-ProfileChoice -token $rawArg -profileList $profiles
    if ($null -eq $pRes) {
        Write-Host "[错误] 未找到匹配的场景参数: $rawArg" -ForegroundColor Red
        return
    }
    $selected = $pRes.Profile
    if ($pRes.PresetOnly) { $presetOnly = $true }
} else {
    $fileStatus = Get-ModelFileStatus -modelObj $modelCfg
    Write-Host "==============================================================" -ForegroundColor Cyan
    Write-Host "  Qwen4-35B-A3B 场景化加载与 Preset 调度器 (最高优先权)" -ForegroundColor Cyan
    Write-Host "==============================================================" -ForegroundColor Cyan
    Write-Host "模型: $($modelCfg.name)" -ForegroundColor DarkCyan
    Write-Host "状态: $($fileStatus.Label) | 目录: $($modelCfg.model_dir)" -ForegroundColor $fileStatus.Color
    Write-Host ""

    for ($i = 0; $i -lt $profiles.Count; $i++) {
        $p   = $profiles[$i]
        $ld  = Merge-LoadConfig $root.defaults.load $p.load
        $vis = if ([bool]$ld.disable_vision_mmproj) { "关视觉" } else { "含视觉" }
        $num = $i + 1
        Write-Host ("  [{0}] {1}" -f $num, $p.name) -ForegroundColor White
        Write-Host ("      ID: {0} | ctx={1} | batch={2} | KV={3} | {4} | 思考={5}" -f `
            $p.id, $ld.context_length, $ld.eval_batch_size, $ld.kv_cache_quant_k, $vis, $p.inference.thinking_ui) -ForegroundColor DarkGray
    }

    Write-Host ""
    Write-Host "提示：输入 1~$($profiles.Count) 或场景 ID 加载并同步预设；输入 编号p（如 4p）免重载仅同步预设；输入 q 退出。" -ForegroundColor DarkYellow

    while ($null -eq $selected) {
        $choice = (Read-Host "`n请选择场景").Trim()
        if ($choice -match '^[qQ]$') {
            Write-Host "已取消。" -ForegroundColor Gray
            return
        }
        $pRes = Resolve-ProfileChoice -token $choice -profileList $profiles
        if ($null -eq $pRes) {
            Write-Host "[提示] 无效输入，请输入 1~$($profiles.Count)、编号p 或场景 ID。" -ForegroundColor Yellow
            continue
        }
        $selected   = $pRes.Profile
        $presetOnly = $pRes.PresetOnly
    }
}

$clipMode        = if ($root.clipboard_mode) { [string]$root.clipboard_mode } else { "prompt" }
$opFields        = Build-OperationFields -profileObj $selected
$savedPresetName = Write-LmPresetFile -mTag $modelTag -profileObj $selected -opFields $opFields

# 免重载快捷分支：同步更新模型默认推理参数 + Preset 文件
if ($presetOnly) {
    $resolvedQuick = Resolve-LmsIndexedModel -lmsPath $lmsExe -modelObj $modelCfg
    if (-not [string]::IsNullOrWhiteSpace($resolvedQuick.RelativePath)) {
        $relWinQuick = ($resolvedQuick.RelativePath -replace '/', '\').TrimStart('\')
        $cfgRoot     = Join-Path $env:USERPROFILE ".lmstudio\.internal\user-concrete-model-default-config"
        $targetCfg   = Join-Path $cfgRoot "$relWinQuick.json"
        if (Test-Path -LiteralPath $targetCfg) {
            try {
                $existingCfg = [System.IO.File]::ReadAllText($targetCfg, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
                $loadFields  = if ($existingCfg.load -and $existingCfg.load.fields) { @($existingCfg.load.fields) } else { @() }
                $updatedCfg  = [ordered]@{
                    preset    = ""
                    operation = [ordered]@{ fields = @($opFields) }
                    load      = [ordered]@{ fields = $loadFields }
                }
                [System.IO.File]::WriteAllText($targetCfg, ($updatedCfg | ConvertTo-Json -Depth 10 -EscapeHandling Default), $utf8NoBom)
                Write-Host "`n[免重载模式] 已同步更新模型默认推理参数并生成 Preset [$savedPresetName]。" -ForegroundColor DarkCyan
            } catch {}
        }
    }
    Show-PresetAndCopy -profileObj $selected -clipMode $clipMode -savedPresetName $savedPresetName
    return
}

# ==================== 正式加载前置校验 ====================
if (-not (Test-Path -LiteralPath $lmsExe)) {
    Write-Host "[错误] 未找到 LM Studio CLI: $lmsExe" -ForegroundColor Red
    return
}

$fileCheck = Get-ModelFileStatus -modelObj $modelCfg
if (-not $fileCheck.Ready) {
    Write-Host "[错误] 本地模型文件不完整 ($($fileCheck.Label))，请先核查目录: $($modelCfg.model_dir)" -ForegroundColor Red
    foreach ($ms in $fileCheck.MissingShards) { Write-Host "  缺失: $ms" -ForegroundColor Yellow }
    return
}

$load = Merge-LoadConfig $root.defaults.load $selected.load

Write-Host ""
Write-Host "[已选场景] $($selected.name)" -ForegroundColor Cyan
Write-Host "[场景要点] $($selected.summary)" -ForegroundColor DarkCyan
Write-Host ""

# ==================== 步骤 1：确保 LM Studio Server 在线并校准索引 ====================
$serverUrl = if ($modelCfg.server_url) { ([string]$modelCfg.server_url).TrimEnd('/') } else { "http://127.0.0.1:1234" }
$serverUp  = $false
try {
    [void](Invoke-RestMethod -Uri "$serverUrl/api/v1/models" -Method Get -TimeoutSec 3)
    $serverUp = $true
} catch {
    $serverUp = $false
}

if (-not $serverUp) {
    Write-Host "[1/5] 检测到本地服务未启动，正在启动 lms server..." -ForegroundColor Yellow
    & $lmsExe server start
    Start-Sleep -Seconds 2
} else {
    Write-Host "[1/5] LM Studio 服务运行正常 ($serverUrl)" -ForegroundColor Green
}

$resolved         = Resolve-LmsIndexedModel -lmsPath $lmsExe -modelObj $modelCfg
$effectiveKey     = $resolved.ModelKey
$effectiveRelPath = $resolved.RelativePath
$effectiveId      = if (-not [string]::IsNullOrWhiteSpace($modelCfg.identifier)) { [string]$modelCfg.identifier } else { $effectiveKey }

if ($resolved.AutoMatched) {
    Write-Host "  [自动校准] 已匹配 LM Studio 实载索引 -> modelKey: $effectiveKey" -ForegroundColor DarkCyan
}

# ==================== 步骤 2：全量覆写底层模型默认配置 JSON ====================
if (-not [string]::IsNullOrWhiteSpace($effectiveRelPath)) {
    $relWinPath   = ($effectiveRelPath -replace '/', '\').TrimStart('\')
    $cfgRoot      = Join-Path $env:USERPROFILE ".lmstudio\.internal\user-concrete-model-default-config"
    $targetCfg    = Join-Path $cfgRoot "$relWinPath.json"
    $targetCfgDir = Split-Path -Parent $targetCfg

    if (-not (Test-Path -LiteralPath $targetCfgDir)) {
        [void][System.IO.Directory]::CreateDirectory($targetCfgDir)
    }

    $bakPath = "$targetCfg.bak"
    if ((Test-Path -LiteralPath $targetCfg) -and -not (Test-Path -LiteralPath $bakPath)) {
        Copy-Item -LiteralPath $targetCfg -Destination $bakPath -Force
        Write-Host "  [备份] 已保存原始底层配置至: $bakPath" -ForegroundColor DarkGray
    }

    $fields = [System.Collections.Generic.List[object]]::new()
    $fields.Add([ordered]@{ key = "llm.load.contextLength"; value = [int]$load.context_length })
    $fields.Add([ordered]@{ key = "llm.load.numParallelSessions"; value = [int]$load.parallel })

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
    $fields.Add([ordered]@{
        key   = "llm.load.llama.kCacheQuantizationType"
        value = if (-not [string]::IsNullOrWhiteSpace($kQuant)) { [ordered]@{ checked = $true; value = $kQuant } } else { [ordered]@{ checked = $false; value = "f16" } }
    })

    $vQuant = [string]$load.kv_cache_quant_v
    $fields.Add([ordered]@{
        key   = "llm.load.llama.vCacheQuantizationType"
        value = if (-not [string]::IsNullOrWhiteSpace($vQuant)) { [ordered]@{ checked = $true; value = $vQuant } } else { [ordered]@{ checked = $false; value = "f16" } }
    })

    $defaultCfgObj = [ordered]@{
        preset    = ""
        operation = [ordered]@{ fields = @($opFields) }
        load      = [ordered]@{ fields = @($fields.ToArray()) }
    }

    $cfgJson = $defaultCfgObj | ConvertTo-Json -Depth 10 -EscapeHandling Default
    [System.IO.File]::WriteAllText($targetCfg, $cfgJson, $utf8NoBom)
    Write-Host "[2/5] 已同步写入底层默认配置 (Load + System Prompt + 推理参数) 及 Preset [$savedPresetName]" -ForegroundColor Green
}

# ==================== 步骤 3：按场景切换视觉权重 (mmproj) ====================
$mmprojDisabledByUs = @()
if (-not [string]::IsNullOrWhiteSpace($modelCfg.model_dir) -and (Test-Path -LiteralPath $modelCfg.model_dir)) {
    $mmFiles  = @(Get-ChildItem -LiteralPath $modelCfg.model_dir -Filter "*mmproj*.gguf" -File -ErrorAction SilentlyContinue)
    $disFiles = @(Get-ChildItem -LiteralPath $modelCfg.model_dir -Filter "*mmproj*.gguf.disabled" -File -ErrorAction SilentlyContinue)

    if ([bool]$load.disable_vision_mmproj) {
        if ($mmFiles.Count -gt 0) {
            foreach ($mf in $mmFiles) {
                $dst = "$($mf.FullName).disabled"
                Move-Item -LiteralPath $mf.FullName -Destination $dst -Force
                $mmprojDisabledByUs += @{ Src = $mf.FullName; Dst = $dst }
                Write-Host "[3/5] 已屏蔽视觉权重释放显存: $($mf.Name) -> .disabled" -ForegroundColor Yellow
            }
        } elseif ($disFiles.Count -gt 0) {
            Write-Host "[3/5] 视觉权重已处于屏蔽状态 (.disabled)" -ForegroundColor DarkCyan
        } else {
            Write-Host "[3/5] 模型目录无 mmproj 视觉文件，纯文本加载无需屏蔽" -ForegroundColor DarkGray
        }
    } else {
        if ($disFiles.Count -gt 0) {
            foreach ($df in $disFiles) {
                $orig = $df.FullName -replace '\.disabled$', ''
                Move-Item -LiteralPath $df.FullName -Destination $orig -Force
                Write-Host "[3/5] 已恢复视觉权重供多模态使用: $(Split-Path -Leaf $orig)" -ForegroundColor DarkCyan
            }
        } elseif ($mmFiles.Count -gt 0) {
            Write-Host "[3/5] 视觉权重正常就绪 ($($mmFiles[0].Name))" -ForegroundColor Green
        } else {
            Write-Host "[3/5] [提示] 未检测到 *mmproj*.gguf，当前将以纯文本模式加载" -ForegroundColor Yellow
        }
    }
}

# ==================== 步骤 4：卸载旧 LLM 实例 ====================
Write-Host "[4/5] 检查并清理已加载的 LLM 实例..." -ForegroundColor Cyan
$psRaw       = (& $lmsExe ps --json) -join "`n"
$loadedItems = @()
if (-not [string]::IsNullOrWhiteSpace($psRaw)) {
    try { $loadedItems = @($psRaw | ConvertFrom-Json) } catch { $loadedItems = @() }
}

foreach ($inst in $loadedItems) {
    if ($inst.type -ne "llm") { continue }
    $shouldUnload = ([bool]$modelCfg.unload_other_llms) -or ($inst.modelKey -eq $effectiveKey) -or ($inst.identifier -eq $effectiveId)
    if ($shouldUnload) {
        $targetId = if ($inst.identifier) { $inst.identifier } else { $inst.modelKey }
        Write-Host "  -> 卸载旧实例: $targetId" -ForegroundColor DarkYellow
        & $lmsExe unload $targetId | Out-Null
    }
}

# ==================== 步骤 5：以最高优先权 CLI 参数加载模型 ====================
$cliArgs = [System.Collections.Generic.List[string]]::new()
$cliArgs.Add("load")
$cliArgs.Add($effectiveKey)
$cliArgs.Add("--context-length"); $cliArgs.Add([string]$load.context_length)
$cliArgs.Add("--parallel");       $cliArgs.Add([string]$load.parallel)

if ($null -ne $load.gpu_offload -and "$($load.gpu_offload)" -ne "auto" -and "$($load.gpu_offload)" -ne "") {
    $cliArgs.Add("--gpu")
    $cliArgs.Add([string]$load.gpu_offload)
}
if (-not [string]::IsNullOrWhiteSpace($effectiveId)) {
    $cliArgs.Add("--identifier")
    $cliArgs.Add($effectiveId)
}
if ($null -ne $load.ttl_seconds -and [int]$load.ttl_seconds -gt 0) {
    $cliArgs.Add("--ttl")
    $cliArgs.Add([string]$load.ttl_seconds)
}
if ($null -ne $load.mtp_enabled) {
    if ([bool]$load.mtp_enabled) {
        $cliArgs.Add("--speculative-draft-mtp")
        if ($null -ne $load.mtp_max_tokens)               { $cliArgs.Add("--speculative-draft-max-tokens");               $cliArgs.Add([string]$load.mtp_max_tokens) }
        if ($null -ne $load.mtp_min_tokens)               { $cliArgs.Add("--speculative-draft-min-tokens");               $cliArgs.Add([string]$load.mtp_min_tokens) }
        if ($null -ne $load.mtp_min_continue_probability) { $cliArgs.Add("--speculative-draft-min-continue-probability"); $cliArgs.Add([string]$load.mtp_min_continue_probability) }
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

if ($exitCode -ne 0 -and $mmprojDisabledByUs.Count -gt 0) {
    Write-Host "`n[自动回滚] 屏蔽 mmproj 触发 LM Studio 索引缓存报错，正在恢复视觉文件并兜底重试加载..." -ForegroundColor Yellow
    foreach ($m in $mmprojDisabledByUs) {
        if (Test-Path -LiteralPath $m.Dst) { Move-Item -LiteralPath $m.Dst -Destination $m.Src -Force }
    }
    & $lmsExe @cliArgs
    $exitCode = $LASTEXITCODE
    if ($exitCode -eq 0) {
        Write-Host "[提示] 兜底加载成功！若需彻底生效屏蔽视觉以腾出显存，请完全重启一次 LM Studio 刷新模型索引。" -ForegroundColor Yellow
    }
}

if ($exitCode -ne 0) {
    Write-Host "`n[失败] lms load 返回异常退出码: $exitCode，请检查上方报错日志。" -ForegroundColor Red
    return
}

# ==================== 闭环校验：核对实载参数与底层日志 ====================
Write-Host "`n==================== 实载参数核验 ====================" -ForegroundColor Green
$afterRaw  = (& $lmsExe ps --json) -join "`n"
$afterList = @()
if (-not [string]::IsNullOrWhiteSpace($afterRaw)) {
    try { $afterList = @($afterRaw | ConvertFrom-Json) } catch { $afterList = @() }
}
$loadedNow = $afterList | Where-Object { $_.modelKey -eq $effectiveKey -or $_.identifier -eq $effectiveId } | Select-Object -First 1

if ($loadedNow) {
    Write-Host ("  模型 Key     : {0}" -f $loadedNow.modelKey) -ForegroundColor Gray
    Write-Host ("  API 标识符   : {0}" -f $loadedNow.identifier) -ForegroundColor Gray
    Write-Host ("  实际上下文   : {0} (设定: {1})" -f $loadedNow.contextLength, $load.context_length) -ForegroundColor Gray
    Write-Host ("  实际并发槽位 : {0} (设定: {1})" -f $loadedNow.parallel, $load.parallel) -ForegroundColor Gray
    Write-Host ("  视觉模块状态 : {0}" -f $loadedNow.vision) -ForegroundColor Gray
}

$logDir    = Join-Path $env:USERPROFILE ".lmstudio\server-logs"
$latestLog = Get-ChildItem -LiteralPath $logDir -Recurse -File -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1

if ($latestLog) {
    Write-Host "`n[底层 llama-server 实测启动日志摘要]" -ForegroundColor DarkCyan
    $tailLines = Get-Content -LiteralPath $latestLog.FullName -Tail 90 -Encoding UTF8 -ErrorAction SilentlyContinue
    $matched   = $tailLines | Select-String -Pattern "common_fit_params|offload|per_layer_token_embd|n_cpu_moe|n_threads|n_slots|n_ctx_slot|kv_unified|speculative|multimodal|model loaded"
    foreach ($line in $matched) {
        Write-Host "  $($line.Line.Trim())" -ForegroundColor DarkGray
    }
}

Show-PresetAndCopy -profileObj $selected -clipMode $clipMode -savedPresetName $savedPresetName