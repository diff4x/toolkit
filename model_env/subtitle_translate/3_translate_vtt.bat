<# :
@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul

echo ==============================================================
echo   [3/3] VTT 英中双语翻译引擎 (Qwen4 单模 / 读取 config.json)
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
set "ARG_1=%~1"
"%PWSH%" -NoProfile -ExecutionPolicy Bypass -Command "$code = (Get-Content -LiteralPath $env:SCRIPT_PATH -Raw -Encoding UTF8) -replace '(?s).*<# ---PS--- #>'; & ([ScriptBlock]::Create($code))"

echo.
echo ==============================================================
echo [完成] 所有 .vtt 文件双语化处理完毕！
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

function Get-ModelFileStatus {
    param($modelObj)
    $dir = [string]$modelObj.model_dir
    if ([string]::IsNullOrWhiteSpace($dir) -or -not (Test-Path -LiteralPath $dir)) {
        return @{ Ready = $false; Label = "目录不存在"; Missing = @($dir) }
    }
    $leaf = Split-Path -Leaf ([string]$modelObj.model_relative_path)
    if (-not [string]::IsNullOrWhiteSpace($leaf)) {
        $mainFile = Join-Path $dir $leaf
        if (-not (Test-Path -LiteralPath $mainFile)) {
            return @{ Ready = $false; Label = "主GGUF缺失"; Missing = @($leaf) }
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
                return @{ Ready = $false; Label = "缺分片($($missing.Count)/$total)"; Missing = @($missing.ToArray()) }
            }
        }
    }
    return @{ Ready = $true; Label = "文件就绪"; Missing = @() }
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

# ==================== 1. 加载同级 config.json ====================
$scriptDir  = Split-Path -Parent $env:SCRIPT_PATH
$configPath = Join-Path $scriptDir "config.json"

if (-not (Test-Path -LiteralPath $configPath)) {
    Write-Host "[错误] 未找到同级配置文件: $configPath" -ForegroundColor Red
    return
}

try {
    $cfg = [System.IO.File]::ReadAllText($configPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
} catch {
    Write-Host "[错误] config.json 解析失败，请检查 JSON 语法: $($_.Exception.Message)" -ForegroundColor Red
    return
}

$lmsExe = if (-not [string]::IsNullOrWhiteSpace($cfg.paths.lms)) {
    Resolve-ConfigPath $cfg.paths.lms $scriptDir
} else {
    Join-Path $env:USERPROFILE ".lmstudio\bin\lms.exe"
}

$srcDirAbs = Resolve-ConfigPath $cfg.paths.raw_vtt_dir $scriptDir
$outDirAbs = Resolve-ConfigPath $cfg.paths.bilingual_vtt_dir $scriptDir

$serverUrlRaw = if ($cfg.lm.server_url) { ([string]$cfg.lm.server_url).TrimEnd('/') } else { "http://127.0.0.1:1234" }
$serverRoot   = $serverUrlRaw -replace '/v1$', ''
$LM_BASE_URL  = "$serverRoot/v1"

$AUTO_LOAD    = if ($null -ne $cfg.lm.auto_load)    { [bool]$cfg.lm.auto_load }    else { $true }
$FORCE_RELOAD = if ($null -ne $cfg.lm.force_reload) { [bool]$cfg.lm.force_reload } else { $false }
if ([string]$env:ARG_1 -match '^(-f|--force-reload)$') { $FORCE_RELOAD = $true }

$qwen             = $cfg.qwen
$OUT_SUFFIX       = if ($null -ne $qwen.out_suffix)       { [string]$qwen.out_suffix }       else { "" }
$CFG_PARALLEL     = if ($null -ne $qwen.max_parallel)     { [int]$qwen.max_parallel }        else { 0 }
$BATCH_SIZE       = if ($null -ne $qwen.batch_size)       { [int]$qwen.batch_size }          else { 25 }
$CONTEXT_SIZE     = if ($null -ne $qwen.context_size)     { [int]$qwen.context_size }        else { 5 }
$MAX_TOKENS       = if ($null -ne $qwen.max_tokens)       { [int]$qwen.max_tokens }          else { 4096 }
$TIMEOUT_SEC      = if ($null -ne $qwen.timeout_sec)      { [int]$qwen.timeout_sec }         else { 180 }
$TEMPERATURE      = if ($null -ne $qwen.temperature)      { [double]$qwen.temperature }      else { 0.3 }
$TOP_P            = if ($null -ne $qwen.top_p)            { [double]$qwen.top_p }            else { 0.85 }
$TOP_K            = $qwen.top_k
$MIN_P            = $qwen.min_p
$PRESENCE_PENALTY = $qwen.presence_penalty
$REPEAT_PENALTY   = $qwen.repeat_penalty
$REASONING_EFFORT = if ($null -ne $qwen.reasoning_effort) { [string]$qwen.reasoning_effort } else { "none" }

# 组装术语表
$glossaryLines = [System.Collections.Generic.List[string]]::new()
if ($null -ne $cfg.glossary) {
    foreach ($prop in $cfg.glossary.PSObject.Properties) {
        $glossaryLines.Add("$($prop.Name) = $($prop.Value)")
    }
}
$GLOSSARY = $glossaryLines -join "`n"

$glossaryRule = if (-not [string]::IsNullOrWhiteSpace($GLOSSARY)) {
    "3. 严格遵守以下专有名词译名表：`n$GLOSSARY"
} else {
    "3. 保持全剧人名、地名与专有名词译法前后统一。"
}

$SYSTEM_PROMPT = @"
你是一位资深美剧与动画字幕翻译专家。请将输入的英文字幕翻译为地道、流畅、口语化的简体中文。

翻译准则：
1. 充分结合上下文与剧情节奏：遇到跨时间轴拆分的长句，按中文表达习惯顺畅衔接，同时确保每条译文仍对应各自时间轴上的信息，不串行、不漏译。
2. 保留角色性格与笑点：遇到双关语、俚语或幽默台词，优先意译传神，杜绝生硬翻译腔。
$glossaryRule
4. 语音听写容错：部分英文字幕来自语音识别，若上下文中出现明显同音误听或拼写错误（如将 "Old Reliable" 误听为 "over liable" / "O-Reliable"，或将 "big lug" 误听为 "big love"），请结合前后剧情按真实原意准确翻译；原文语义通顺时切勿过度脑补改写。
5. 格式规范：
   - 若单条原文包含双人对话（以 "- " 开头），中文译文同样保持 "- " 分行。
   - 括号内的音效或旁白说明（如 [laughing]、(sighs)）自然译为中文（如 [大笑]、(叹气)）。
   - 译文中的引号请使用中文引号“”，避免在 JSON 字符串内使用未转义的英文双引号。
6. 严格只输出一个合法 JSON 对象：键为输入的编号字符串，值为对应中文译文。严禁合并、删减或篡改编号，不要输出任何额外说明或 Markdown 代码块标记。
"@

function Test-HasPendingCues {
    param([string]$filePath)
    $raw = [System.IO.File]::ReadAllText($filePath, [System.Text.Encoding]::UTF8)
    $raw = $raw -replace "`r`n", "`n" -replace "`r", "`n"
    foreach ($b in ($raw -split "`n`n+")) {
        if ([string]::IsNullOrWhiteSpace($b)) { continue }
        $lines  = $b.Trim() -split "`n"
        $cueIdx = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match '-->') { $cueIdx = $i; break }
        }
        if ($cueIdx -lt 0 -or $cueIdx -ge ($lines.Count - 1)) { continue }
        $text = ($lines[($cueIdx + 1)..($lines.Count - 1)] -join "`n")
        if ($text -match '\p{IsCJKUnifiedIdeographs}') { continue }
        $plain = ($text -replace '<[^>]+>', '' -replace '\{\\[^}]+\}', '')
        if ($plain -match '[a-zA-Z]') { return $true }
    }
    return $false
}

# ==================== 2. 最高优先权模型自动加载与实载校验 ====================
function Ensure-LmStudioReady {
    param($configObj, [string]$lmsPath, [string]$srvRoot, [bool]$autoLoad, [bool]$forceReload)

    $lmCfg   = $configObj.lm
    $load    = $lmCfg.load
    $qwenCfg = $configObj.qwen
    $hasLms  = Test-Path -LiteralPath $lmsPath

    # 2.1 确保 LM Studio Server 在线
    $serverUp = $false
    try {
        [void](Invoke-RestMethod -Uri "$srvRoot/api/v1/models" -Method Get -TimeoutSec 3)
        $serverUp = $true
    } catch {
        $serverUp = $false
    }

    if (-not $serverUp) {
        if ($autoLoad -and $hasLms) {
            Write-Host "[LM 服务] 检测到本地服务未启动，正在启动 lms server..." -ForegroundColor Yellow
            & $lmsPath server start
            for ($w = 0; $w -lt 10; $w++) {
                Start-Sleep -Seconds 1
                try {
                    [void](Invoke-RestMethod -Uri "$srvRoot/api/v1/models" -Method Get -TimeoutSec 2)
                    $serverUp = $true
                    break
                } catch {}
            }
        }
        if (-not $serverUp) {
            Write-Host "[错误] 无法连接到 LM Studio ($srvRoot)，请先启动 LM Studio 本地服务。" -ForegroundColor Red
            return $null
        }
    }

    if (-not $hasLms) {
        $resp   = Invoke-RestMethod -Uri "$srvRoot/v1/models" -Method Get -TimeoutSec 5
        $models = @($resp.data)
        if ($models.Count -eq 0) {
            Write-Host "[错误] 未检测到可用模型。" -ForegroundColor Red
            return $null
        }
        $fallbackId = if (-not [string]::IsNullOrWhiteSpace($qwenCfg.identifier)) { [string]$qwenCfg.identifier } else { [string]$qwenCfg.model_key }
        $picked = if (-not [string]::IsNullOrWhiteSpace($fallbackId)) { $fallbackId } else { ($models | Where-Object { $_.id -notmatch 'embed' } | Select-Object -First 1).id }
        return [PSCustomObject]@{ ModelId = [string]$picked; ParallelSlots = 1; ContextLength = 0; FromLmsPs = $false }
    }

    # 自动校准 LM Studio 真实索引 key 与相对路径（兼容双分片 GGUF）
    $resolved = Resolve-LmsIndexedModel -lmsPath $lmsPath -modelObj $qwenCfg
    $mKey     = $resolved.ModelKey
    $mRelPath = $resolved.RelativePath
    $mId      = if (-not [string]::IsNullOrWhiteSpace($qwenCfg.identifier)) { [string]$qwenCfg.identifier } else { $mKey }
    if ($resolved.AutoMatched) {
        Write-Host "[自动校准] 已匹配 LM Studio 索引 -> modelKey: $mKey" -ForegroundColor DarkCyan
    }

    # 2.2 读取当前已加载 LLM
    $psRaw      = (& $lmsPath ps --json) -join "`n"
    $loadedLlms = @()
    if (-not [string]::IsNullOrWhiteSpace($psRaw)) {
        try { $loadedLlms = @($psRaw | ConvertFrom-Json | Where-Object { $_.type -eq 'llm' }) } catch { $loadedLlms = @() }
    }

    $existing = $loadedLlms | Where-Object {
        $_.identifier -eq $mId -or $_.modelKey -eq $mKey -or $_.modelKey -eq [string]$qwenCfg.model_key
    } | Select-Object -First 1

    if (-not $autoLoad) {
        if ($loadedLlms.Count -eq 0) {
            Write-Host "[安全拦截] 当前 LM Studio 内存中没有已加载的 LLM 模型！请将 lm.auto_load 设为 true 或手动加载。" -ForegroundColor Red
            return $null
        }
        $target = if ($null -ne $existing) { $existing } elseif ([string]::IsNullOrWhiteSpace($mKey)) { $loadedLlms[0] } else { $null }
        if ($null -eq $target) {
            Write-Host "[错误] 指定模型 ($mId) 未加载。当前已加载: $(($loadedLlms | ForEach-Object { $_.identifier }) -join ', ')" -ForegroundColor Red
            return $null
        }
        return [PSCustomObject]@{
            ModelId       = if ($target.identifier) { [string]$target.identifier } else { [string]$target.modelKey }
            ParallelSlots = if ($target.parallel -and [int]$target.parallel -gt 0) { [int]$target.parallel } else { 1 }
            ContextLength = if ($target.contextLength) { [int]$target.contextLength } else { 0 }
            FromLmsPs     = $true
        }
    }

    # 已就绪且参数一致则直接复用
    if ($null -ne $existing -and -not $forceReload) {
        $ctxMatch = ([int]$existing.contextLength -eq [int]$load.context_length)
        $parMatch = ([int]$existing.parallel -eq [int]$load.parallel)
        if ($ctxMatch -and $parMatch) {
            Write-Host "[模型复用] Qwen4 已加载且参数匹配 (ctx=$($existing.contextLength), parallel=$($existing.parallel))，跳过重载。" -ForegroundColor Green
            return [PSCustomObject]@{
                ModelId       = if ($existing.identifier) { [string]$existing.identifier } else { [string]$existing.modelKey }
                ParallelSlots = [int]$existing.parallel
                ContextLength = [int]$existing.contextLength
                FromLmsPs     = $true
            }
        }
        Write-Host "[参数变更] 已载实例 (ctx=$($existing.contextLength), parallel=$($existing.parallel)) 与 config.json 不一致，将按最高优先权重载..." -ForegroundColor Yellow
    }

    # 校验双分片完整性
    $fileSt = Get-ModelFileStatus -modelObj $qwenCfg
    if (-not $fileSt.Ready) {
        Write-Host "[错误] 本地模型文件不完整 ($($fileSt.Label))，请检查目录: $($qwenCfg.model_dir)" -ForegroundColor Red
        foreach ($ms in $fileSt.Missing) { Write-Host "  缺失: $ms" -ForegroundColor Yellow }
        return $null
    }

    if ([string]::IsNullOrWhiteSpace($mKey)) {
        Write-Host "[错误] 开启了 lm.auto_load，但 config.json 中 qwen.model_key 为空！" -ForegroundColor Red
        return $null
    }

    # 2.3 覆写底层模型默认加载配置（保留已有 operation 预设不覆盖）
    if (-not [string]::IsNullOrWhiteSpace($mRelPath)) {
        $relWinPath   = ($mRelPath -replace '/', '\').TrimStart('\')
        $cfgRoot      = Join-Path $env:USERPROFILE ".lmstudio\.internal\user-concrete-model-default-config"
        $targetCfg    = Join-Path $cfgRoot "$relWinPath.json"
        $targetCfgDir = Split-Path -Parent $targetCfg

        if (-not (Test-Path -LiteralPath $targetCfgDir)) {
            [void][System.IO.Directory]::CreateDirectory($targetCfgDir)
        }

        $existingOpFields = @()
        if (Test-Path -LiteralPath $targetCfg) {
            $bakPath = "$targetCfg.bak"
            if (-not (Test-Path -LiteralPath $bakPath)) {
                Copy-Item -LiteralPath $targetCfg -Destination $bakPath -Force
            }
            try {
                $oldCfg = [System.IO.File]::ReadAllText($targetCfg, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
                if ($oldCfg.operation -and $oldCfg.operation.fields) {
                    $existingOpFields = @($oldCfg.operation.fields)
                }
            } catch {}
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
            operation = [ordered]@{ fields = $existingOpFields }
            load      = [ordered]@{ fields = @($fields.ToArray()) }
        }
        [System.IO.File]::WriteAllText($targetCfg, ($defaultCfgObj | ConvertTo-Json -Depth 10 -EscapeHandling Default), $utf8NoBom)
        Write-Host "[LM 加载] 已更新底层默认加载配置" -ForegroundColor DarkCyan
    }

    # 2.4 可选屏蔽/恢复视觉权重 (mmproj)
    $mmprojDisabledByUs = @()
    if (-not [string]::IsNullOrWhiteSpace($qwenCfg.model_dir) -and (Test-Path -LiteralPath $qwenCfg.model_dir)) {
        if ([bool]$lmCfg.disable_vision_mmproj) {
            foreach ($mf in @(Get-ChildItem -LiteralPath $qwenCfg.model_dir -Filter "*mmproj*.gguf" -File -ErrorAction SilentlyContinue)) {
                $dst = "$($mf.FullName).disabled"
                Move-Item -LiteralPath $mf.FullName -Destination $dst -Force
                $mmprojDisabledByUs += @{ Src = $mf.FullName; Dst = $dst }
                Write-Host "[LM 加载] 已临时屏蔽视觉权重: $($mf.Name) -> .disabled" -ForegroundColor Yellow
            }
        } else {
            foreach ($df in @(Get-ChildItem -LiteralPath $qwenCfg.model_dir -Filter "*mmproj*.gguf.disabled" -File -ErrorAction SilentlyContinue)) {
                $orig = $df.FullName -replace '\.disabled$', ''
                Move-Item -LiteralPath $df.FullName -Destination $orig -Force
                Write-Host "[LM 加载] 已恢复视觉权重: $(Split-Path -Leaf $orig)" -ForegroundColor DarkCyan
            }
        }
    }

    # 2.5 卸载冲突/旧 LLM 实例
    foreach ($inst in $loadedLlms) {
        $shouldUnload = ([bool]$lmCfg.unload_other_llms) -or ($inst.modelKey -eq $mKey) -or ($inst.identifier -eq $mId)
        if ($shouldUnload) {
            $tid = if ($inst.identifier) { $inst.identifier } else { $inst.modelKey }
            Write-Host "[LM 加载] 卸载旧实例: $tid" -ForegroundColor DarkYellow
            & $lmsPath unload $tid | Out-Null
        }
    }

    # 2.6 以最高优先权 CLI 参数加载模型
    $cliArgs = [System.Collections.Generic.List[string]]::new()
    $cliArgs.Add("load")
    $cliArgs.Add($mKey)
    $cliArgs.Add("--context-length"); $cliArgs.Add([string]$load.context_length)
    $cliArgs.Add("--parallel");       $cliArgs.Add([string]$load.parallel)

    if ($null -ne $load.gpu_offload -and "$($load.gpu_offload)" -ne "auto" -and "$($load.gpu_offload)" -ne "") {
        $cliArgs.Add("--gpu"); $cliArgs.Add([string]$load.gpu_offload)
    }
    if (-not [string]::IsNullOrWhiteSpace($mId)) {
        $cliArgs.Add("--identifier"); $cliArgs.Add($mId)
    }
    if ($null -ne $load.ttl_seconds -and [int]$load.ttl_seconds -gt 0) {
        $cliArgs.Add("--ttl"); $cliArgs.Add([string]$load.ttl_seconds)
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

    Write-Host "[LM 加载] 正在按最高优先权加载模型: lms $($cliArgs -join ' ')" -ForegroundColor Cyan
    & $lmsPath @cliArgs
    $exitCode = $LASTEXITCODE

    if ($exitCode -ne 0 -and $mmprojDisabledByUs.Count -gt 0) {
        Write-Host "[自动回滚] 屏蔽 mmproj 触发 LM Studio 索引缓存报错，恢复视觉文件并兜底重试..." -ForegroundColor Yellow
        foreach ($m in $mmprojDisabledByUs) {
            if (Test-Path -LiteralPath $m.Dst) { Move-Item -LiteralPath $m.Dst -Destination $m.Src -Force }
        }
        & $lmsPath @cliArgs
        $exitCode = $LASTEXITCODE
    }

    if ($exitCode -ne 0) {
        Write-Host "[错误] 模型加载失败 (ExitCode=$exitCode)，已中止翻译。" -ForegroundColor Red
        return $null
    }

    $afterRaw  = (& $lmsPath ps --json) -join "`n"
    $afterList = @()
    if (-not [string]::IsNullOrWhiteSpace($afterRaw)) {
        try { $afterList = @($afterRaw | ConvertFrom-Json) } catch { $afterList = @() }
    }
    $loadedNow = $afterList | Where-Object { $_.identifier -eq $mId -or $_.modelKey -eq $mKey } | Select-Object -First 1
    if ($null -eq $loadedNow) {
        Write-Host "[错误] 加载完成但未在 lms ps 中检测到目标实例。" -ForegroundColor Red
        return $null
    }

    return [PSCustomObject]@{
        ModelId       = if ($loadedNow.identifier) { [string]$loadedNow.identifier } else { [string]$loadedNow.modelKey }
        ParallelSlots = if ($loadedNow.parallel -and [int]$loadedNow.parallel -gt 0) { [int]$loadedNow.parallel } else { 1 }
        ContextLength = if ($loadedNow.contextLength) { [int]$loadedNow.contextLength } else { 0 }
        FromLmsPs     = $true
    }
}

# ==================== 3. 主调度流程 ====================
Write-Host "[运行环境] PowerShell $($PSVersionTable.PSVersion)" -ForegroundColor DarkCyan
Write-Host "[配置文件] $configPath (术语表 $($glossaryLines.Count) 条)" -ForegroundColor DarkCyan

if (-not (Test-Path -LiteralPath $srcDirAbs)) {
    Write-Host "[错误] 原字幕目录不存在: $srcDirAbs" -ForegroundColor Red
    return
}
if ([string]::Equals($srcDirAbs, $outDirAbs, [System.StringComparison]::OrdinalIgnoreCase) -and [string]::IsNullOrWhiteSpace($OUT_SUFFIX)) {
    Write-Host "[安全拦截] 输出目录与原字幕目录相同且未设置 out_suffix，已中止以防覆盖原始 .vtt 文件！" -ForegroundColor Red
    return
}
if (-not (Test-Path -LiteralPath $outDirAbs)) {
    [void][System.IO.Directory]::CreateDirectory($outDirAbs)
}

$allFiles = @(Get-ChildItem -LiteralPath $srcDirAbs -Filter "*.vtt" -File | Where-Object {
    if ([string]::IsNullOrWhiteSpace($OUT_SUFFIX)) { $true }
    else { -not $_.BaseName.EndsWith($OUT_SUFFIX, [System.StringComparison]::OrdinalIgnoreCase) }
} | Sort-Object Name)

if ($allFiles.Count -eq 0) {
    Write-Host "[警告] 源目录下没有找到任何待处理的 .vtt 文件！" -ForegroundColor Red
    return
}

$pendingTasks = [System.Collections.Generic.List[object]]::new()
foreach ($f in $allFiles) {
    $targetName = "$($f.BaseName)$OUT_SUFFIX$($f.Extension)"
    $targetPath = Join-Path $outDirAbs $targetName
    $isResume   = Test-Path -LiteralPath $targetPath
    $readPath   = if ($isResume) { $targetPath } else { $f.FullName }

    if (Test-HasPendingCues $readPath) {
        $pendingTasks.Add([PSCustomObject]@{
            DisplayName = $f.Name
            ReadPath    = $readPath
            TargetPath  = $targetPath
            IsResume    = $isResume
        })
    }
}

$skippedCount = $allFiles.Count - $pendingTasks.Count
Write-Host "[任务扫描] 共 $($allFiles.Count) 个文件 | 跳过已完成 $skippedCount 个 | 待翻译 $($pendingTasks.Count) 个" -ForegroundColor Cyan

if ($pendingTasks.Count -eq 0) {
    Write-Host "[提示] 所有字幕均已完成双语化，输出位于: $outDirAbs" -ForegroundColor Green
    return
}

$lmInst = Ensure-LmStudioReady -configObj $cfg -lmsPath $lmsExe -srvRoot $serverRoot -autoLoad $AUTO_LOAD -forceReload $FORCE_RELOAD
if ($null -eq $lmInst) { return }

$activeModel = $lmInst.ModelId
$slots       = $lmInst.ParallelSlots

if ($CFG_PARALLEL -le 0) {
    $MAX_PARALLEL = $slots
    $parallelNote = "自动对齐实载槽位"
} elseif ($lmInst.FromLmsPs -and $CFG_PARALLEL -gt $slots) {
    $MAX_PARALLEL = $slots
    $parallelNote = "config 设为 $CFG_PARALLEL，已自动限流至实载槽位 $slots 防爆上下文"
} else {
    $MAX_PARALLEL = $CFG_PARALLEL
    $parallelNote = "按 config 设定"
}

$sampleDesc = "temp=$TEMPERATURE, top_p=$TOP_P"
if ($null -ne $TOP_K)            { $sampleDesc += ", top_k=$TOP_K" }
if ($null -ne $MIN_P)            { $sampleDesc += ", min_p=$MIN_P" }
if ($null -ne $PRESENCE_PENALTY) { $sampleDesc += ", pres=$PRESENCE_PENALTY" }
if ($null -ne $REPEAT_PENALTY)   { $sampleDesc += ", rep=$REPEAT_PENALTY" }
if (-not [string]::IsNullOrWhiteSpace($REASONING_EFFORT)) { $sampleDesc += ", reasoning=$REASONING_EFFORT" }

Write-Host "[实载模型] $activeModel" -ForegroundColor Green
Write-Host "[实例状态] 上下文: $($lmInst.ContextLength) | 实载槽位: $slots | 执行并行度: $MAX_PARALLEL ($parallelNote)" -ForegroundColor Green
Write-Host "[推理参数] batch=$BATCH_SIZE | ctx_lines=$CONTEXT_SIZE | timeout=${TIMEOUT_SEC}s | $sampleDesc" -ForegroundColor DarkCyan
Write-Host "[源目录]   $srcDirAbs (只读)" -ForegroundColor Green
Write-Host "[输出目录] $outDirAbs" -ForegroundColor Green
Write-Host ""

$globalSw  = [System.Diagnostics.Stopwatch]::StartNew()
$logLock   = [object]::new()
$stats     = @{ DoneFiles = 0; TotalAdded = 0; TotalPending = 0 }
$totalTodo = $pendingTasks.Count

# ==================== 4. 翻译执行池 (单路/多路自适应) ====================
$pendingTasks | ForEach-Object -ThrottleLimit $MAX_PARALLEL -Parallel {
    $task            = $_
    $baseUrl         = $using:LM_BASE_URL
    $modelId         = $using:activeModel
    $batchSize       = $using:BATCH_SIZE
    $contextSize     = $using:CONTEXT_SIZE
    $maxTokens       = $using:MAX_TOKENS
    $timeoutSec      = $using:TIMEOUT_SEC
    $temperature     = $using:TEMPERATURE
    $topP            = $using:TOP_P
    $topK            = $using:TOP_K
    $minP            = $using:MIN_P
    $presencePenalty = $using:PRESENCE_PENALTY
    $repeatPenalty   = $using:REPEAT_PENALTY
    $reasoningEffort = $using:REASONING_EFFORT
    $systemPrompt    = $using:SYSTEM_PROMPT
    $logLock         = $using:logLock
    $stats           = $using:stats
    $totalTodo       = $using:totalTodo
    $utf8NoBom       = [System.Text.UTF8Encoding]::new($false)

    function Write-SyncLog {
        param([string]$message, [ConsoleColor]$color = [ConsoleColor]::Gray)
        $ts = (Get-Date).ToString("HH:mm:ss")
        [System.Threading.Monitor]::Enter($logLock)
        try {
            Write-Host "[$ts] $message" -ForegroundColor $color
        } finally {
            [System.Threading.Monitor]::Exit($logLock)
        }
    }

    function Get-CleanSubtitleText {
        param([string]$rawText)
        $t = $rawText -replace '<[^>]+>', ''
        $t = $t -replace '\{\\[^}]+\}', ''
        $t = [System.Net.WebUtility]::HtmlDecode($t)

        $sb = [System.Text.StringBuilder]::new()
        foreach ($line in ($t -split "`n")) {
            $trimmed = $line.Trim()
            if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
            if ($sb.Length -gt 0) {
                if ($trimmed -match '^[-–—]') { [void]$sb.Append("`n") }
                else                          { [void]$sb.Append(" ") }
            }
            [void]$sb.Append($trimmed)
        }
        return ($sb.ToString() -replace ' {2,}', ' ').Trim()
    }

    function Invoke-LocalBatchTranslate {
        param([array]$batchItems, [array]$contextLines, [string]$fileTag)

        $inputMap = [ordered]@{}
        foreach ($item in $batchItems) {
            $inputMap[[string]$item.BlockIdx] = $item.CleanText
        }
        $inputJson = $inputMap | ConvertTo-Json -Depth 5 -EscapeHandling Default

        $userPrompt = ""
        if ($contextLines.Count -gt 0) {
            $ctxBlock = $contextLines -join "`n"
            $userPrompt += "【前文参考（仅用于衔接语境，切勿输出到 JSON 中）】`n$ctxBlock`n`n"
        }
        $userPrompt += "【待翻译字幕 JSON（共 $($batchItems.Count) 条）】`n$inputJson"

        $payload = @{
            model       = $modelId
            temperature = $temperature
            top_p       = $topP
            max_tokens  = $maxTokens
            messages    = @(
                @{ role = "system"; content = $systemPrompt },
                @{ role = "user";   content = $userPrompt }
            )
        }
        if ($null -ne $topK)            { $payload["top_k"]            = [int]$topK }
        if ($null -ne $minP)            { $payload["min_p"]            = [double]$minP }
        if ($null -ne $presencePenalty) { $payload["presence_penalty"] = [double]$presencePenalty }
        if ($null -ne $repeatPenalty)   { $payload["repeat_penalty"]   = [double]$repeatPenalty }
        if (-not [string]::IsNullOrWhiteSpace($reasoningEffort)) {
            $payload["reasoning_effort"] = $reasoningEffort
        }

        $bodyJson  = $payload | ConvertTo-Json -Depth 10 -Compress -EscapeHandling Default
        $bodyBytes = [System.Text.Encoding]::UTF8.GetBytes($bodyJson)
        $url       = "$baseUrl/chat/completions"

        $retry = 2
        while ($retry -gt 0) {
            try {
                $respObj = Invoke-RestMethod -Uri $url -Method Post `
                    -Body $bodyBytes -ContentType "application/json; charset=utf-8" `
                    -TimeoutSec $timeoutSec

                $choice  = $respObj.choices[0]
                $content = [string]$choice.message.content

                if ($choice.finish_reason -eq "length") {
                    throw "输出达到 max_tokens ($maxTokens) 上限被截断，建议调大 max_tokens 或调小 batch_size"
                }
                if ([string]::IsNullOrWhiteSpace($content)) {
                    throw "模型返回空内容"
                }
                if ($content -match '<think>' -and $content -notmatch '</think>') {
                    throw "思考过程未闭合即被截断"
                }

                $content = ($content -replace '(?s)<think>.*?</think>', '').Trim()
                $content = $content -replace '(?s)^```(?:json)?\s*', '' -replace '(?s)\s*```$', ''

                $startIdx = $content.IndexOf('{')
                $endIdx   = $content.LastIndexOf('}')
                if ($startIdx -lt 0 -or $endIdx -le $startIdx) {
                    throw "未检测到有效 JSON 对象"
                }

                $jsonStr   = $content.Substring($startIdx, $endIdx - $startIdx + 1)
                $resultMap = @{}

                try {
                    $parsed = $jsonStr | ConvertFrom-Json -AsHashtable
                    foreach ($kv in $parsed.GetEnumerator()) {
                        $val = [string]$kv.Value
                        if (-not [string]::IsNullOrWhiteSpace($val)) {
                            $resultMap[[string]$kv.Key] = $val.Trim()
                        }
                    }
                } catch {
                    $normJson = $jsonStr -replace "`r`n", "`n" -replace "`r", "`n"
                    foreach ($m in [regex]::Matches($normJson, '(?m)^\s*"(\d+)"\s*:\s*"(.*)"\s*,?\s*$')) {
                        $k = $m.Groups[1].Value
                        $v = [regex]::Replace($m.Groups[2].Value, '\\(["\\nrt])', {
                            param($x)
                            switch ($x.Groups[1].Value) {
                                '"' { '"' }
                                '\' { '\' }
                                'n' { "`n" }
                                'r' { "" }
                                't' { "`t" }
                            }
                        })
                        if (-not [string]::IsNullOrWhiteSpace($v)) {
                            $resultMap[$k] = $v.Trim()
                        }
                    }
                    if ($resultMap.Count -eq 0) { throw }
                    Write-SyncLog "[$fileTag] JSON 含未转义引号，已启用容错解析成功提取 $($resultMap.Count) 条" DarkYellow
                }

                return $resultMap
            } catch {
                $retry--
                Write-SyncLog "[$fileTag] 推理异常: $($_.Exception.Message) (剩余重试: $retry)" Yellow
                Start-Sleep -Seconds 2
            }
        }
        return @{}
    }

    # ---------- 单文件串行翻译主逻辑 (只读源 -> 写目标) ----------
    $fileSw  = [System.Diagnostics.Stopwatch]::StartNew()
    $tag     = $task.DisplayName
    $content = [System.IO.File]::ReadAllText($task.ReadPath, [System.Text.Encoding]::UTF8)
    $content = $content -replace "`r`n", "`n" -replace "`r", "`n"

    $blocks = [System.Collections.Generic.List[string]]::new()
    foreach ($b in ($content -split "`n`n+")) {
        if (-not [string]::IsNullOrWhiteSpace($b)) { $blocks.Add($b.Trim()) }
    }

    $pendingCues   = [System.Collections.Generic.List[object]]::new()
    $contextBuffer = [System.Collections.Generic.List[string]]::new()

    for ($idx = 0; $idx -lt $blocks.Count; $idx++) {
        $lines    = $blocks[$idx] -split "`n"
        $cueIndex = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match '-->') { $cueIndex = $i; break }
        }
        if ($cueIndex -lt 0 -or $cueIndex -ge ($lines.Count - 1)) { continue }

        $originalText = $lines[($cueIndex + 1)..($lines.Count - 1)] -join "`n"
        if ([string]::IsNullOrWhiteSpace($originalText)) { continue }

        if ($originalText -match '\p{IsCJKUnifiedIdeographs}') {
            if ($pendingCues.Count -eq 0) {
                $contextBuffer.Add(($originalText -replace "`n", " / "))
                if ($contextBuffer.Count -gt $contextSize) { $contextBuffer.RemoveAt(0) }
            }
            continue
        }

        $cleanText = Get-CleanSubtitleText $originalText
        if ($cleanText -notmatch '[a-zA-Z]') { continue }

        $pendingCues.Add([PSCustomObject]@{
            BlockIdx     = $idx
            Header       = ($lines[0..$cueIndex] -join "`n")
            OriginalText = $originalText
            CleanText    = $cleanText
        })
    }

    $totalPending = $pendingCues.Count
    if ($totalPending -eq 0) { return }

    $modeTag = if ($task.IsResume) { "断点续传" } else { "新建输出" }
    Write-SyncLog "[$tag] 开始翻译 ($modeTag)，待处理 $totalPending 条..." Cyan
    $addedCount = 0

    for ($offset = 0; $offset -lt $totalPending; $offset += $batchSize) {
        $batchSw = [System.Diagnostics.Stopwatch]::StartNew()
        $endIdx  = [Math]::Min($offset + $batchSize - 1, $totalPending - 1)
        $batch   = for ($k = $offset; $k -le $endIdx; $k++) { $pendingCues[$k] }

        $translatedMap = Invoke-LocalBatchTranslate -batchItems @($batch) -contextLines $contextBuffer.ToArray() -fileTag $tag

        $missingItems = @($batch | Where-Object { -not $translatedMap.ContainsKey([string]$_.BlockIdx) })
        if ($missingItems.Count -gt 0 -and $missingItems.Count -le 5) {
            Write-SyncLog "[$tag] 批次 $($offset+1)-$($endIdx+1) 缺 $($missingItems.Count) 条，自动补译..." DarkYellow
            foreach ($miss in $missingItems) {
                $singleMap = Invoke-LocalBatchTranslate -batchItems @($miss) -contextLines $contextBuffer.ToArray() -fileTag $tag
                $mKey = [string]$miss.BlockIdx
                if ($singleMap.ContainsKey($mKey)) { $translatedMap[$mKey] = $singleMap[$mKey] }
            }
        }

        foreach ($item in $batch) {
            $key = [string]$item.BlockIdx
            if ($translatedMap.ContainsKey($key)) {
                $zh = $translatedMap[$key]
                $blocks[$item.BlockIdx] = $item.Header + "`n" + $item.OriginalText + "`n" + $zh
                $addedCount++

                $contextBuffer.Add("$($item.CleanText) => $zh")
                if ($contextBuffer.Count -gt $contextSize) { $contextBuffer.RemoveAt(0) }
            }
        }

        $tmpPath = "$($task.TargetPath).tmp"
        [System.IO.File]::WriteAllText($tmpPath, ($blocks -join "`r`n`r`n"), $utf8NoBom)
        [System.IO.File]::Move($tmpPath, $task.TargetPath, $true)

        $batchSw.Stop()
        $pct = [Math]::Round((($endIdx + 1) / $totalPending) * 100)
        Write-SyncLog "[$tag] 批次 $($offset+1)-$($endIdx+1)/$totalPending ($pct%) | 用时 $([Math]::Round($batchSw.Elapsed.TotalSeconds, 1))s" DarkGray
    }

    $fileSw.Stop()
    [System.Threading.Monitor]::Enter($logLock)
    try {
        $stats.DoneFiles++
        $stats.TotalAdded   += $addedCount
        $stats.TotalPending += $totalPending
        $doneNow = $stats.DoneFiles
    } finally {
        [System.Threading.Monitor]::Exit($logLock)
    }

    Write-SyncLog "[$tag] 完成！新增 $addedCount/$totalPending 条 | 耗时 $([Math]::Round($fileSw.Elapsed.TotalSeconds, 1))s | 总进度 $doneNow/$totalTodo 集" Green
}

$globalSw.Stop()
Write-Host ""
Write-Host "[统计] 完成 $($stats.DoneFiles)/$totalTodo 个文件，共新增 $($stats.TotalAdded)/$($stats.TotalPending) 条中文译文，总耗时 $([Math]::Round($globalSw.Elapsed.TotalSeconds, 1))s。" -ForegroundColor Green
Write-Host "[输出] 双语字幕已保存至: $outDirAbs" -ForegroundColor Green