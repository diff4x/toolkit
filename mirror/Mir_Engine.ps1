#requires -version 5.1
<#
多任务两阶段高速镜像引擎 (SSD -> SSD)
特性:
- 独立 JSON 配置文件，支持多组任务按顺序执行 (A->X, B->Y ...)
- 三重盘符防错：卷标/卷序列号硬校验 + 路径嵌套/空源熔断 + 执行前全景盘符交互确认
- Stage 1: 大文件 (>=10MB) /S /J /MT:4
- Stage 2: 小文件与完整镜像 /MIR /MT:32
- 按任务隔离的 Defender 临时排除项管理、异常清理与遗留恢复
- 根目录镜像到子目录后自动清除目标目录的隐藏(H)与系统(S)属性
- 分任务与全局汇总报告 + 中英文失败文件自动提取
#>

[CmdletBinding()]
param(
    [string]$ConfigPath = "",
    [switch]$NoDefenderExclusion,
    [switch]$CleanupOnly,
    [switch]$ShowDrives,
    [switch]$Yes
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# 在脚本正文解析默认配置路径（规避 PowerShell 5.1 param 块中 $PSScriptRoot 为空的问题）
$ScriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $PSScriptRoot
} elseif ($MyInvocation.MyCommand.Path) {
    Split-Path -Parent $MyInvocation.MyCommand.Path
} else {
    (Get-Location).Path
}

if ([string]::IsNullOrWhiteSpace($ConfigPath)) {
    $ConfigPath = Join-Path $ScriptDir "mirror_config.json"
}

# ================= 基础辅助函数 =================

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($id)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-ObjProp {
    param(
        $Obj,
        [string]$Name,
        $Default = $null
    )
    if ($null -eq $Obj) { return $Default }
    if ($Obj.PSObject.Properties.Match($Name).Count -gt 0) {
        $val = $Obj.$Name
        if ($null -ne $val) { return $val }
    }
    return $Default
}

function Format-RobocopyPath {
    param([string]$Path)
    $p = $Path.Trim()
    if ($p -match '^[A-Za-z]:\\?$') {
        return ($p.Substring(0, 2) + '\')
    }
    return $p.TrimEnd('\')
}

function Normalize-ComparePath {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path)) { return "" }
    return $Path.Trim().TrimEnd('\').ToLowerInvariant()
}

function Normalize-Serial {
    param([string]$Serial)
    if ([string]::IsNullOrWhiteSpace($Serial)) { return "" }
    return ($Serial -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
}

function Format-SerialDisplay {
    param([string]$Serial)
    $s = Normalize-Serial $Serial
    if ($s.Length -eq 8) { return "$($s.Substring(0,4))-$($s.Substring(4,4))" }
    if ([string]::IsNullOrWhiteSpace($s)) { return "(无)" }
    return $s
}

function Get-SafeFolderName {
    param([string]$Name)
    $clean = ($Name -replace '[\\/:*?"<>|\s]+', '_').Trim('_')
    if ([string]::IsNullOrWhiteSpace($clean)) { return "Job" }
    return $clean
}

function Get-DriveTypeName {
    param([int]$Type)
    switch ($Type) {
        2 { return "可移动盘" }
        3 { return "本地硬盘" }
        4 { return "网络驱动器" }
        5 { return "光驱" }
        default { return "其他($Type)" }
    }
}

function Get-PathVolumeInfo {
    param([string]$Path)

    if ($Path -match '^\\\\') {
        return [PSCustomObject]@{
            IsLocal     = $false
            Exists      = (Test-Path -LiteralPath $Path -ErrorAction SilentlyContinue)
            DriveId     = "UNC"
            DriveType   = "网络共享"
            Label       = "(UNC共享)"
            LabelRaw    = ""
            SerialRaw   = ""
            SerialDisp  = "(无)"
            FileSystem  = "SMB"
            SizeGB      = $null
            FreeGB      = $null
            SummaryText = "UNC 网络共享"
        }
    }

    if ($Path -notmatch '^([A-Za-z]):') {
        return [PSCustomObject]@{
            IsLocal     = $false
            Exists      = $false
            DriveId     = "未知"
            DriveType   = "无效路径"
            Label       = "(无效)"
            LabelRaw    = ""
            SerialRaw   = ""
            SerialDisp  = "(无)"
            FileSystem  = ""
            SizeGB      = $null
            FreeGB      = $null
            SummaryText = "无效盘符路径"
        }
    }

    $driveId = $Matches[1].ToUpperInvariant() + ":"
    $disk = Get-CimInstance -ClassName Win32_LogicalDisk -Filter "DeviceID='$driveId'" -ErrorAction SilentlyContinue

    if ($null -eq $disk) {
        return [PSCustomObject]@{
            IsLocal     = $true
            Exists      = $false
            DriveId     = $driveId
            DriveType   = "未挂载"
            Label       = "(盘符不存在)"
            LabelRaw    = ""
            SerialRaw   = ""
            SerialDisp  = "(无)"
            FileSystem  = ""
            SizeGB      = $null
            FreeGB      = $null
            SummaryText = "$driveId [未找到该盘符]"
        }
    }

    $label = if ([string]::IsNullOrWhiteSpace($disk.VolumeName)) { "(无卷标)" } else { $disk.VolumeName }
    $fs = if ([string]::IsNullOrWhiteSpace($disk.FileSystem)) { "未知" } else { $disk.FileSystem }
    $sizeGB = if ($null -ne $disk.Size -and $disk.Size -gt 0) { [math]::Round($disk.Size / 1GB, 1) } else { 0 }
    $freeGB = if ($null -ne $disk.FreeSpace) { [math]::Round($disk.FreeSpace / 1GB, 1) } else { 0 }
    $serialDisp = Format-SerialDisplay $disk.VolumeSerialNumber
    $typeName = Get-DriveTypeName ([int]$disk.DriveType)

    return [PSCustomObject]@{
        IsLocal     = $true
        Exists      = $true
        DriveId     = $driveId
        DriveType   = $typeName
        Label       = $label
        LabelRaw    = [string]$disk.VolumeName
        SerialRaw   = Normalize-Serial $disk.VolumeSerialNumber
        SerialDisp  = $serialDisp
        FileSystem  = $fs
        SizeGB      = $sizeGB
        FreeGB      = $freeGB
        SummaryText = "$driveId [$label] | SN:$serialDisp | $fs | $typeName | 总 ${sizeGB}GB / 余 ${freeGB}GB"
    }
}

function Show-AllLocalDrives {
    Write-Host "========================================================================" -ForegroundColor Cyan
    Write-Host " 当前系统已挂载盘符一览（可直接复制卷标或序列号到 mirror_config.json）" -ForegroundColor Cyan
    Write-Host "========================================================================" -ForegroundColor Cyan
    $disks = @(Get-CimInstance -ClassName Win32_LogicalDisk -ErrorAction SilentlyContinue | Sort-Object DeviceID)
    foreach ($d in $disks) {
        $info = Get-PathVolumeInfo -Path ($d.DeviceID + "\")
        Write-Host ("  {0}" -f $info.SummaryText)
    }
    Write-Host "========================================================================" -ForegroundColor Cyan
}

function Test-PathsOverlap {
    param([string]$PathA, [string]$PathB)
    $a = [System.IO.Path]::GetFullPath($PathA).TrimEnd('\').ToLowerInvariant() + '\'
    $b = [System.IO.Path]::GetFullPath($PathB).TrimEnd('\').ToLowerInvariant() + '\'
    return ($a -eq $b) -or $a.StartsWith($b) -or $b.StartsWith($a)
}

function Clear-TargetRootHiddenSystemAttributes {
    param(
        [string]$Source,
        [string]$Target
    )
    $isSourceDriveRoot = ($Source -match '^[A-Za-z]:\\?$')
    $isTargetSubDir    = ($Target -notmatch '^[A-Za-z]:\\?$') -and ($Target -notmatch '^\\\\[^\\]+\\[^\\]+\\?$')

    if (-not $isSourceDriveRoot -or -not $isTargetSubDir) {
        return "无需修正（非根目录到子目录映射）"
    }

    if (-not [System.IO.Directory]::Exists($Target)) {
        return "跳过（目标目录不存在）"
    }

    try {
        $item = Get-Item -LiteralPath $Target -Force -ErrorAction Stop
        $mask = [System.IO.FileAttributes]::Hidden -bor [System.IO.FileAttributes]::System

        if (($item.Attributes -band $mask) -eq 0) {
            return "无需修正（目标目录未携带系统/隐藏属性）"
        }

        $item.Attributes = $item.Attributes -band (-bnot $mask)
        $item.Refresh()

        if (($item.Attributes -band $mask) -eq 0) {
            Write-Host "  [属性修正] 已移除目标目录的系统/隐藏属性: $Target" -ForegroundColor Green
            return "已清除目标目录的系统/隐藏属性"
        } else {
            Write-Host "  [属性修正] 警告: 尝试清除后目标目录仍存在系统/隐藏属性: $Target" -ForegroundColor Yellow
            return "警告：清除未生效，请手动执行 attrib -s -h `"$Target`""
        }
    }
    catch {
        Write-Host "  [属性修正] 警告: 清除系统/隐藏属性失败 ($Target): $($_.Exception.Message)" -ForegroundColor Yellow
        return "失败: $($_.Exception.Message)"
    }
}

# ================= Defender 排除项安全管理 =================

function Test-SafeExclusionPath {
    param([string]$Path)
    if ($Path -match '^\\\\') { return $false }
    $full = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($full -match '^[A-Za-z]:$') { return $false }
    if ($full -match '^[A-Za-z]:\\(Windows|Program Files|Program Files \(x86\)|ProgramData|Users)$') { return $false }
    return $true
}

function Get-CurrentDefenderExclusions {
    $pref = Get-MpPreference -ErrorAction Stop
    if ($null -eq $pref.ExclusionPath) { return @() }
    return @($pref.ExclusionPath | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
}

function Test-PathInDefenderExclusions {
    param([string]$Path)
    $normTarget = Normalize-ComparePath $Path
    foreach ($item in @(Get-CurrentDefenderExclusions)) {
        if ((Normalize-ComparePath $item) -eq $normTarget) { return $true }
    }
    return $false
}

function Read-DefenderStateItems {
    param([string]$StateFile)
    $items = New-Object System.Collections.Generic.List[object]
    if (-not (Test-Path -LiteralPath $StateFile)) { return @() }

    try {
        $raw = Get-Content -LiteralPath $StateFile -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($null -eq $raw) { return @() }

        if ($raw.PSObject.Properties.Match('ManagedPaths').Count -gt 0 -and $null -ne $raw.ManagedPaths) {
            foreach ($m in @($raw.ManagedPaths)) {
                if ($m -and (Get-ObjProp $m 'Path')) { $items.Add($m) }
            }
        } elseif ($raw.PSObject.Properties.Match('Path').Count -gt 0 -and -not [string]::IsNullOrWhiteSpace($raw.Path)) {
            $items.Add($raw)
        }
    }
    catch {
        Write-Host "[Defender] 读取遗留状态文件失败: $($_.Exception.Message)" -ForegroundColor Yellow
    }
    return @($items.ToArray())
}

function Save-DefenderStateItems {
    param(
        [string]$StateFile,
        $Items
    )
    $arr = @($Items | Where-Object { $null -ne $_ })
    if ($arr.Count -eq 0) {
        if (Test-Path -LiteralPath $StateFile) {
            Remove-Item -LiteralPath $StateFile -Force -ErrorAction SilentlyContinue
        }
        return
    }
    $wrapper = [PSCustomObject]@{ ManagedPaths = $arr }
    $wrapper | ConvertTo-Json -Depth 4 | Out-File -LiteralPath $StateFile -Encoding UTF8 -Force
}

function Remove-ManagedDefenderExclusion {
    param(
        [string]$PathToRemove,
        [string]$StateFile
    )
    $ok = $false
    try {
        if (Test-PathInDefenderExclusions -Path $PathToRemove) {
            Remove-MpPreference -ExclusionPath $PathToRemove -ErrorAction Stop
            if (Test-PathInDefenderExclusions -Path $PathToRemove) {
                Write-Host "[Defender] 警告: 已尝试移除但排除项仍存在: $PathToRemove" -ForegroundColor Yellow
            } else {
                Write-Host "[Defender] 已移除临时排除项: $PathToRemove" -ForegroundColor Green
                $ok = $true
            }
        } else {
            Write-Host "[Defender] 排除项已不存在，无需移除: $PathToRemove" -ForegroundColor DarkGray
            $ok = $true
        }
    }
    catch {
        Write-Host "[Defender] 错误: 移除排除项失败 ($PathToRemove): $($_.Exception.Message)" -ForegroundColor Red
        Write-Host "[Defender] 请以管理员身份手动执行: Remove-MpPreference -ExclusionPath `"$PathToRemove`"" -ForegroundColor Yellow
    }

    if ($ok -and -not [string]::IsNullOrWhiteSpace($StateFile)) {
        $norm = Normalize-ComparePath $PathToRemove
        $remaining = @(Read-DefenderStateItems -StateFile $StateFile | Where-Object { (Normalize-ComparePath $_.Path) -ne $norm })
        Save-DefenderStateItems -StateFile $StateFile -Items $remaining
    }
    return $ok
}

# ================= Robocopy 执行与日志解析 =================

function Get-RobocopyExitDescription {
    param([int]$Code)
    if ($Code -eq 0) { return "0 - 无变化（完全一致，无需复制）" }
    $flags = New-Object System.Collections.Generic.List[string]
    if ($Code -band 1)  { $flags.Add("已复制文件") }
    if ($Code -band 2)  { $flags.Add("检测到/清理了多余文件或目录") }
    if ($Code -band 4)  { $flags.Add("存在文件/目录类型不匹配") }
    if ($Code -band 8)  { $flags.Add("存在复制失败文件(达到重试上限)") }
    if ($Code -band 16) { $flags.Add("严重错误(权限/路径/参数异常)") }
    return "$Code - $($flags -join '；')"
}

function Extract-RobocopyErrors {
    param([string]$LogPath, [string]$Tag)
    $results = New-Object System.Collections.Generic.List[string]
    if (-not (Test-Path -LiteralPath $LogPath)) { return @() }

    $lines = @(Get-Content -LiteralPath $LogPath -Encoding Unicode -ErrorAction SilentlyContinue)
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i].Trim()
        if ($line -match '^\d{4}/\d{2}/\d{2}\s+\d{2}:\d{2}:\d{2}\s+(ERROR|错误)\s+\d+' -or
            $line -match '^(ERROR|错误)\s*:') {
            $entry = "[$Tag] $line"
            if (($i + 1) -lt $lines.Count) {
                $next = $lines[$i + 1].Trim()
                if (-not [string]::IsNullOrWhiteSpace($next) -and
                    $next -notmatch '^\d{4}/\d{2}/\d{2}\s+\d{2}:\d{2}:\d{2}' -and
                    $next -notmatch '^-{5,}') {
                    $entry += " | 详情: $next"
                }
            }
            $results.Add($entry)
        }
    }
    return @($results.ToArray())
}

function Extract-RobocopySummary {
    param([string]$LogPath)
    if (-not (Test-Path -LiteralPath $LogPath)) { return "(未找到日志文件)" }

    $lines = @(Get-Content -LiteralPath $LogPath -Encoding Unicode -ErrorAction SilentlyContinue)
    if ($lines.Count -eq 0) { return "(日志为空)" }

    $startIdx = -1
    for ($i = $lines.Count - 1; $i -ge 0; $i--) {
        if ($lines[$i] -match '(Total\s+Copied|总数\s+复制)') {
            $startIdx = [Math]::Max(0, $i - 1)
            break
        }
    }
    if ($startIdx -ge 0) {
        return ($lines[$startIdx..($lines.Count - 1)] -join [Environment]::NewLine).Trim()
    }
    $tailStart = [Math]::Max(0, $lines.Count - 20)
    return ($lines[$tailStart..($lines.Count - 1)] -join [Environment]::NewLine).Trim()
}

function Invoke-RobocopyStage {
    param(
        [string]$StageName,
        [string]$ErrorTag,
        [string[]]$Arguments,
        [string]$LogPath
    )
    Write-Host "  [$StageName] 开始执行..." -ForegroundColor Cyan
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & robocopy.exe @Arguments | Out-Null
    $rc = $LASTEXITCODE
    $sw.Stop()

    $color = if ($rc -ge 8) { "Red" } else { "Green" }
    Write-Host ("  [$StageName] 结束 | 耗时: {0} | 退出码: {1}" -f $sw.Elapsed.ToString("hh\:mm\:ss\.ff"), (Get-RobocopyExitDescription $rc)) -ForegroundColor $color

    return [PSCustomObject]@{
        Name     = $StageName
        ExitCode = $rc
        Meaning  = Get-RobocopyExitDescription $rc
        Elapsed  = $sw.Elapsed
        LogPath  = $LogPath
        Errors   = @(Extract-RobocopyErrors -LogPath $LogPath -Tag $ErrorTag)
        Summary  = Extract-RobocopySummary -LogPath $LogPath
    }
}

# ================= 主流程 =================

if ($ShowDrives) {
    Show-AllLocalDrives
    exit 0
}

if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) {
    throw "找不到配置文件: $ConfigPath"
}

$config = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$isAdmin = Test-IsAdmin

$logRoot = Get-ObjProp $config "LogRoot" "E:\mir_logs"
$stopOnJobError = [bool](Get-ObjProp $config "StopOnJobError" $false)
$defaults = Get-ObjProp $config "Defaults" $null

$defLargeBytes = [long](Get-ObjProp $defaults "LargeFileThresholdBytes" 10485760)
$defLargeMT    = [int](Get-ObjProp $defaults "LargeThreads" 4)
$defSmallMT    = [int](Get-ObjProp $defaults "SmallThreads" 32)
$defUseDef     = [bool](Get-ObjProp $defaults "UseDefenderExclusion" $true)
$defUseFft     = [bool](Get-ObjProp $defaults "UseFft" $false)
$defClearSH    = [bool](Get-ObjProp $defaults "ClearTargetHiddenSystem" $true)

$globalExDirs  = @(Get-ObjProp $config "GlobalExcludeDirs" @())
$globalExFiles = @(Get-ObjProp $config "GlobalExcludeFiles" @())
$rawJobs       = @(Get-ObjProp $config "Jobs" @())

New-Item -ItemType Directory -Path $logRoot -Force | Out-Null
$stateFile = Join-Path $logRoot "defender_state.json"

Write-Host "========================================================================" -ForegroundColor Cyan
Write-Host " 多任务两阶段智能镜像引擎" -ForegroundColor Cyan
Write-Host " 配置文件 : $ConfigPath"
Write-Host " 管理员   : $isAdmin"
Write-Host " 日志根径 : $logRoot"
Write-Host "========================================================================" -ForegroundColor Cyan

# 1. 启动前检查并清理上次异常退出遗留的 Defender 排除项
$leftovers = @(Read-DefenderStateItems -StateFile $stateFile)
if ($leftovers.Count -gt 0) {
    Write-Host "[Defender] 检测到 $($leftovers.Count) 条上次未清理的排除项记录：" -ForegroundColor Yellow
    foreach ($item in $leftovers) {
        Write-Host "  - $($item.Path) (任务: $(Get-ObjProp $item 'JobName' '未知'), 创建于: $(Get-ObjProp $item 'CreatedAt' '未知'))" -ForegroundColor Yellow
        if ($isAdmin) {
            Remove-ManagedDefenderExclusion -PathToRemove $item.Path -StateFile $stateFile | Out-Null
        } else {
            Write-Host "  [警告] 非管理员权限无法自动清理，请以管理员身份运行 -CleanupOnly。" -ForegroundColor Red
        }
    }
} elseif ($CleanupOnly) {
    Write-Host "[Defender] 未检测到由本工具创建的遗留排除项记录。" -ForegroundColor Green
}

if ($CleanupOnly) {
    exit 0
}

# 2. 解析并预检所有已启用任务（含盘符、卷标、序列号、路径防呆校验）
$enabledJobs = New-Object System.Collections.Generic.List[object]
$validationErrors = New-Object System.Collections.Generic.List[string]
$jobIdx = 0

foreach ($j in $rawJobs) {
    $enabled = [bool](Get-ObjProp $j "Enabled" $true)
    if (-not $enabled) { continue }

    $jobIdx++
    $jobName = Get-ObjProp $j "Name" "Job_$jobIdx"
    $srcRaw  = Get-ObjProp $j "Source" ""
    $dstRaw  = Get-ObjProp $j "Target" ""

    if ([string]::IsNullOrWhiteSpace($srcRaw) -or [string]::IsNullOrWhiteSpace($dstRaw)) {
        $validationErrors.Add("任务 [$jobName] 缺少 Source 或 Target 配置。")
        continue
    }

    $srcClean = Format-RobocopyPath $srcRaw
    $dstClean = Format-RobocopyPath $dstRaw
    $srcVol   = Get-PathVolumeInfo $srcClean
    $dstVol   = Get-PathVolumeInfo $dstClean

    $expSrcLabel  = [string](Get-ObjProp $j "ExpectedSourceLabel" "")
    $expSrcSerial = Normalize-Serial ([string](Get-ObjProp $j "ExpectedSourceSerial" ""))
    $expDstLabel  = [string](Get-ObjProp $j "ExpectedTargetLabel" "")
    $expDstSerial = Normalize-Serial ([string](Get-ObjProp $j "ExpectedTargetSerial" ""))

    if (-not $srcVol.Exists) {
        $validationErrors.Add("任务 [$jobName] 源盘符不存在或未挂载: $srcClean")
    } elseif (-not (Test-Path -LiteralPath $srcClean -PathType Container)) {
        $validationErrors.Add("任务 [$jobName] 源目录不存在: $srcClean")
    } else {
        $probe = @(Get-ChildItem -LiteralPath $srcClean -Force -ErrorAction SilentlyContinue | Select-Object -First 1)
        if ($probe.Count -eq 0) {
            $validationErrors.Add("任务 [$jobName] 安全熔断：源目录 $srcClean 为空或无法枚举，拒绝执行 /MIR。")
        }
    }

    if (-not $dstVol.Exists) {
        $validationErrors.Add("任务 [$jobName] 目标盘符不存在或未挂载: $dstClean")
    }

    if ($srcVol.Exists -and $dstVol.Exists -and (Test-PathsOverlap -PathA $srcClean -PathB $dstClean)) {
        $validationErrors.Add("任务 [$jobName] 危险路径：源目录 ($srcClean) 与目标目录 ($dstClean) 相同或互相包含！")
    }

    if (-not [string]::IsNullOrWhiteSpace($expSrcLabel) -and $srcVol.Exists) {
        if ($srcVol.LabelRaw -ine $expSrcLabel) {
            $validationErrors.Add("任务 [$jobName] 源盘卷标不匹配！期望 [$expSrcLabel]，实际 [$($srcVol.Label)] ($($srcVol.DriveId))")
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($expSrcSerial) -and $srcVol.Exists) {
        if ($srcVol.SerialRaw -ne $expSrcSerial) {
            $validationErrors.Add("任务 [$jobName] 源盘序列号不匹配！期望 [$(Format-SerialDisplay $expSrcSerial)]，实际 [$($srcVol.SerialDisp)] ($($srcVol.DriveId))")
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($expDstLabel) -and $dstVol.Exists) {
        if ($dstVol.LabelRaw -ine $expDstLabel) {
            $validationErrors.Add("任务 [$jobName] 目标盘卷标不匹配！期望 [$expDstLabel]，实际 [$($dstVol.Label)] ($($dstVol.DriveId))")
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($expDstSerial) -and $dstVol.Exists) {
        if ($dstVol.SerialRaw -ne $expDstSerial) {
            $validationErrors.Add("任务 [$jobName] 目标盘序列号不匹配！期望 [$(Format-SerialDisplay $expDstSerial)]，实际 [$($dstVol.SerialDisp)] ($($dstVol.DriveId))")
        }
    }

    $jobExDirs  = @($globalExDirs + @(Get-ObjProp $j "ExcludeDirs" @()) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
    $jobExFiles = @($globalExFiles + @(Get-ObjProp $j "ExcludeFiles" @()) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)

    $enabledJobs.Add([PSCustomObject]@{
        Index                   = $jobIdx
        Name                    = $jobName
        Source                  = $srcClean
        Target                  = $dstClean
        SourceVol               = $srcVol
        TargetVol               = $dstVol
        LargeBytes              = [long](Get-ObjProp $j "LargeFileThresholdBytes" $defLargeBytes)
        LargeThreads            = [int](Get-ObjProp $j "LargeThreads" $defLargeMT)
        SmallThreads            = [int](Get-ObjProp $j "SmallThreads" $defSmallMT)
        UseDefenderExclusion    = [bool](Get-ObjProp $j "UseDefenderExclusion" $defUseDef)
        UseFft                  = [bool](Get-ObjProp $j "UseFft" $defUseFft)
        ClearTargetHiddenSystem = [bool](Get-ObjProp $j "ClearTargetHiddenSystem" $defClearSH)
        ExcludeDirs             = $jobExDirs
        ExcludeFiles            = $jobExFiles
        LabelSerialLocked       = (-not [string]::IsNullOrWhiteSpace($expSrcLabel) -or -not [string]::IsNullOrWhiteSpace($expSrcSerial) -or -not [string]::IsNullOrWhiteSpace($expDstLabel) -or -not [string]::IsNullOrWhiteSpace($expDstSerial))
    })
}

if ($enabledJobs.Count -eq 0) {
    Write-Host "配置文件中没有已启用的镜像任务 (Enabled: true)。" -ForegroundColor Yellow
    exit 0
}

# 3. 展示盘符确认清单
Write-Host ""
Write-Host "================ 待执行镜像任务与盘符核对 ================" -ForegroundColor Yellow
foreach ($job in $enabledJobs) {
    $lockTag = if ($job.LabelSerialLocked) { "[已通过卷标/序列号强校验]" } else { "[未配置卷标/序列号锁定]" }
    Write-Host ""
    Write-Host ("  #{0} 任务: {1}  {2}" -f $job.Index, $job.Name, $lockTag) -ForegroundColor White
    Write-Host ("     源路径  : {0}" -f $job.Source) -ForegroundColor Cyan
    Write-Host ("     源盘信息: {0}" -f $job.SourceVol.SummaryText) -ForegroundColor DarkCyan
    Write-Host ("     目标路径: {0}  (注意: Stage 2 将执行 /MIR，删除目标中多余文件)" -f $job.Target) -ForegroundColor Magenta
    Write-Host ("     目标信息: {0}" -f $job.TargetVol.SummaryText) -ForegroundColor DarkMagenta
    Write-Host ("     参数    : 大文件>={0}MB (/J /MT:{1}) | 小文件/MIR (/MT:{2}){3}{4}" -f `
        [math]::Round($job.LargeBytes / 1MB, 1), $job.LargeThreads, $job.SmallThreads, `
        $(if ($job.UseFft) { " | /FFT" } else { "" }), `
        $(if ($job.ClearTargetHiddenSystem) { " | 自动取消目标S/H属性" } else { "" })) -ForegroundColor Gray

    if ($job.TargetVol.Exists -and $job.TargetVol.FileSystem -match '^(exFAT|FAT32)$' -and -not $job.UseFft) {
        Write-Host "     [提示] 目标盘为 $($job.TargetVol.FileSystem)，建议在配置中开启 UseFft: true 避免增量误重拷。" -ForegroundColor Yellow
    }
}
Write-Host ""
Write-Host "==========================================================" -ForegroundColor Yellow

if ($validationErrors.Count -gt 0) {
    Write-Host ""
    Write-Host "[预检拦截] 发现以下严重问题，已中止全部镜像任务：" -ForegroundColor Red
    foreach ($err in $validationErrors) {
        Write-Host "  x $err" -ForegroundColor Red
    }
    Write-Host ""
    Write-Host "提示: 可运行 Run_Mir.bat -ShowDrives 查看当前所有盘符的卷标与序列号。" -ForegroundColor Yellow
    exit 16
}

# 4. 人工盘符最终确认
if (-not $Yes) {
    Write-Host ""
    Write-Host "请仔细核对以上每一组的【盘符、卷标、容量、源->目标方向】！" -ForegroundColor Yellow
    $answer = Read-Host "确认无误并开始镜像请输入大写的 Y（直接回车或输入其他内容将取消）"
    if ($answer -cne "Y") {
        Write-Host "已取消执行，未对任何磁盘做出修改。" -ForegroundColor Yellow
        exit 0
    }
} else {
    Write-Host "[确认] 已通过 -Yes 参数跳过交互确认。" -ForegroundColor DarkYellow
}

# 5. 按顺序依次执行所有已启用任务
$runStamp = Get-Date -Format "yyyyMMdd_HHmmss"
$runDir   = Join-Path $logRoot $runStamp
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

$overallSw = [System.Diagnostics.Stopwatch]::StartNew()
$jobReports = New-Object System.Collections.Generic.List[object]
$allErrors  = New-Object System.Collections.Generic.List[string]
$overallExitCode = 0

foreach ($job in $enabledJobs) {
    $jobTag = "{0:D2}_{1}" -f $job.Index, (Get-SafeFolderName $job.Name)
    $jobLogDir = Join-Path $runDir $jobTag
    New-Item -ItemType Directory -Path $jobLogDir -Force | Out-Null

    Write-Host ""
    Write-Host "------------------------------------------------------------------------" -ForegroundColor Cyan
    Write-Host ("开始任务 [{0}/{1}] {2}: {3}  ==>  {4}" -f $job.Index, $enabledJobs.Count, $job.Name, $job.Source, $job.Target) -ForegroundColor Cyan
    Write-Host "------------------------------------------------------------------------" -ForegroundColor Cyan

    $jobSw = [System.Diagnostics.Stopwatch]::StartNew()
    $stage1Res = $null
    $stage2Res = $null
    $jobErrors = New-Object System.Collections.Generic.List[string]
    $ownedExcl = $null
    $defNote   = "未启用"
    $attrNote  = "未启用"
    $jobFatalMsg = $null

    try {
        # 按任务独立管理 Defender 临时排除项
        if ($NoDefenderExclusion -or -not $job.UseDefenderExclusion) {
            $defNote = "已跳过（配置或命令行禁用）"
        } elseif (-not $isAdmin) {
            $defNote = "已跳过（非管理员权限）"
            Write-Host "  [Defender] 非管理员权限，跳过临时排除项。" -ForegroundColor Yellow
        } elseif (-not (Test-SafeExclusionPath $job.Target)) {
            $defNote = "安全拒绝（禁止排除根目录或系统目录）"
            Write-Host "  [Defender] 安全拒绝: 不允许排除根目录或系统目录 ($($job.Target))。" -ForegroundColor Red
        } else {
            try {
                if (Test-PathInDefenderExclusions -Path $job.Target) {
                    $defNote = "原本已在排除列表中（退出时保持原状）"
                    Write-Host "  [Defender] 目标已在排除列表中，保持原状: $($job.Target)" -ForegroundColor DarkGray
                } else {
                    $stateItems = @(Read-DefenderStateItems -StateFile $stateFile)
                    $stateItems += [PSCustomObject]@{
                        Path      = $job.Target
                        JobName   = $job.Name
                        CreatedAt = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
                        PID       = $PID
                    }
                    Save-DefenderStateItems -StateFile $stateFile -Items $stateItems

                    Add-MpPreference -ExclusionPath $job.Target -ErrorAction Stop
                    $ownedExcl = $job.Target
                    $defNote = "已临时添加"
                    Write-Host "  [Defender] 已临时添加排除项: $($job.Target)" -ForegroundColor Green
                }
            }
            catch {
                $normT = Normalize-ComparePath $job.Target
                $remain = @(Read-DefenderStateItems -StateFile $stateFile | Where-Object { (Normalize-ComparePath $_.Path) -ne $normT })
                Save-DefenderStateItems -StateFile $stateFile -Items $remain
                $defNote = "添加失败（继续执行）: $($_.Exception.Message)"
                Write-Host "  [Defender] 警告: 添加排除项失败，继续镜像。" -ForegroundColor Yellow
            }
        }

        # 组装公共排除参数
        $commonArgs = New-Object System.Collections.Generic.List[string]
        if ($job.UseFft) { $commonArgs.Add("/FFT") }
        if ($job.ExcludeDirs.Count -gt 0) {
            $commonArgs.Add("/XD")
            foreach ($d in $job.ExcludeDirs) { $commonArgs.Add((Format-RobocopyPath $d)) }
        }
        if ($job.ExcludeFiles.Count -gt 0) {
            $commonArgs.Add("/XF")
            foreach ($f in $job.ExcludeFiles) { $commonArgs.Add($f) }
        }

        # Stage 1: 大文件
        $s1Log = Join-Path $jobLogDir "stage1_large.log"
        $s1Args = @(
            $job.Source, $job.Target,
            "/S",
            "/MIN:$($job.LargeBytes)",
            "/J",
            "/MT:$($job.LargeThreads)",
            "/COPY:DAT",
            "/R:1", "/W:1",
            "/XJ",
            "/NP", "/NFL", "/NDL",
            "/UNILOG:$s1Log"
        ) + $commonArgs.ToArray()

        $stage1Res = Invoke-RobocopyStage -StageName "Stage 1 - 大文件" -ErrorTag "$($job.Name)/Stage1" -Arguments $s1Args -LogPath $s1Log
        foreach ($e in $stage1Res.Errors) { $jobErrors.Add($e); $allErrors.Add($e) }

        if ($stage1Res.ExitCode -ge 16) {
            throw "Stage 1 返回致命退出码 $($stage1Res.ExitCode)，已中止本任务 Stage 2 (/MIR)。"
        }

        # Stage 2: 小文件与完整镜像
        $s2Log = Join-Path $jobLogDir "stage2_mirror.log"
        $s2Args = @(
            $job.Source, $job.Target,
            "/MIR",
            "/MT:$($job.SmallThreads)",
            "/COPY:DAT",
            "/R:1", "/W:1",
            "/XJ",
            "/NP", "/NFL", "/NDL",
            "/UNILOG:$s2Log"
        ) + $commonArgs.ToArray()

        $stage2Res = Invoke-RobocopyStage -StageName "Stage 2 - 小文件与完整镜像" -ErrorTag "$($job.Name)/Stage2" -Arguments $s2Args -LogPath $s2Log
        foreach ($e in $stage2Res.Errors) { $jobErrors.Add($e); $allErrors.Add($e) }
    }
    catch {
        $jobFatalMsg = $_.Exception.Message
        $errLine = "[$($job.Name)/Fatal] $jobFatalMsg"
        $jobErrors.Add($errLine)
        $allErrors.Add($errLine)
        Write-Host "  [错误] $jobFatalMsg" -ForegroundColor Red
    }
    finally {
        $jobSw.Stop()

        if ($job.ClearTargetHiddenSystem) {
            $attrNote = Clear-TargetRootHiddenSystemAttributes -Source $job.Source -Target $job.Target
        } else {
            $attrNote = "已跳过（配置禁用）"
        }

        if ($null -ne $ownedExcl) {
            $removed = Remove-ManagedDefenderExclusion -PathToRemove $ownedExcl -StateFile $stateFile
            $defNote += $(if ($removed) { " -> 已安全移除" } else { " -> 移除失败(请手动检查)" })
        }
    }

    # 写出单任务失败清单
    $jobFailedPath = Join-Path $jobLogDir "failed_files.txt"
    if ($jobErrors.Count -gt 0) {
        $jobErrors | Out-File -LiteralPath $jobFailedPath -Encoding UTF8
    } else {
        "本任务无失败文件记录。" | Out-File -LiteralPath $jobFailedPath -Encoding UTF8
    }

    $rc1 = if ($stage1Res) { $stage1Res.ExitCode } else { -1 }
    $rc2 = if ($stage2Res) { $stage2Res.ExitCode } else { -1 }
    $jobFailed = ($null -ne $jobFatalMsg) -or ($rc1 -ge 8) -or ($rc2 -ge 8) -or ($jobErrors.Count -gt 0)
    $jobExit = if ($null -ne $jobFatalMsg) { 16 } elseif ($rc2 -ge 8) { $rc2 } elseif ($rc1 -ge 8) { $rc1 } else { 0 }
    if ($jobExit -gt $overallExitCode) { $overallExitCode = $jobExit }

    $jobReports.Add([PSCustomObject]@{
        Job          = $job
        Elapsed      = $jobSw.Elapsed
        Stage1       = $stage1Res
        Stage2       = $stage2Res
        DefenderNote = $defNote
        AttrFixNote  = $attrNote
        ErrorCount   = $jobErrors.Count
        FailedFile   = $jobFailedPath
        HasFailure   = $jobFailed
        FatalMessage = $jobFatalMsg
        ExitCode     = $jobExit
    })

    if ($jobFailed -and $stopOnJobError) {
        Write-Host "[中止] 已开启 StopOnJobError，任务 [$($job.Name)] 失败，停止后续任务。" -ForegroundColor Red
        break
    }
}

$overallSw.Stop()

# 6. 生成全局失败清单与总报告
$allFailedPath = Join-Path $runDir "all_failed_files.txt"
$summaryPath   = Join-Path $runDir "mirror_summary_report.txt"

if ($allErrors.Count -gt 0) {
    $allErrors | Out-File -LiteralPath $allFailedPath -Encoding UTF8
} else {
    "本次全部镜像任务均无失败文件记录。" | Out-File -LiteralPath $allFailedPath -Encoding UTF8
}

$overallStatus = if ($overallExitCode -ge 8 -or $allErrors.Count -gt 0) {
    "完成，但存在失败任务或错误条目（请检查 all_failed_files.txt）"
} else {
    "全部成功（无致命复制错误）"
}

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine("========================================================================")
[void]$sb.AppendLine("多任务两阶段镜像总报告")
[void]$sb.AppendLine("========================================================================")
[void]$sb.AppendLine("生成时间   : $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
[void]$sb.AppendLine("最终状态   : $overallStatus")
[void]$sb.AppendLine("执行任务数 : $($jobReports.Count) / $($enabledJobs.Count)")
[void]$sb.AppendLine("总耗时     : $($overallSw.Elapsed.ToString('hh\:mm\:ss\.ff'))")
[void]$sb.AppendLine("总错误条数 : $($allErrors.Count)")
[void]$sb.AppendLine("总失败清单 : $allFailedPath")

foreach ($r in $jobReports) {
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("------------------------------------------------------------------------")
    [void]$sb.AppendLine("[任务 #$($r.Job.Index)] $($r.Job.Name)")
    [void]$sb.AppendLine("源目录     : $($r.Job.Source)  ($($r.Job.SourceVol.SummaryText))")
    [void]$sb.AppendLine("目标目录   : $($r.Job.Target)  ($($r.Job.TargetVol.SummaryText))")
    [void]$sb.AppendLine("耗时       : $($r.Elapsed.ToString('hh\:mm\:ss\.ff'))")
    [void]$sb.AppendLine("Defender   : $($r.DefenderNote)")
    [void]$sb.AppendLine("属性修正   : $($r.AttrFixNote)")
    [void]$sb.AppendLine("错误条数   : $($r.ErrorCount) ($($r.FailedFile))")
    if ($r.FatalMessage) { [void]$sb.AppendLine("致命错误   : $($r.FatalMessage)") }

    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("  Stage 1: $(if ($r.Stage1) { "$($r.Stage1.Meaning) | 耗时 $($r.Stage1.Elapsed.ToString('hh\:mm\:ss\.ff'))" } else { '未执行' })")
    if ($r.Stage1) { [void]$sb.AppendLine($r.Stage1.Summary) }

    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("  Stage 2: $(if ($r.Stage2) { "$($r.Stage2.Meaning) | 耗时 $($r.Stage2.Elapsed.ToString('hh\:mm\:ss\.ff'))" } else { '未执行' })")
    if ($r.Stage2) { [void]$sb.AppendLine($r.Stage2.Summary) }
}

if ($allErrors.Count -gt 0) {
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("------------------------------------------------------------------------")
    [void]$sb.AppendLine("错误条目预览（前 50 条）:")
    foreach ($e in ($allErrors | Select-Object -First 50)) { [void]$sb.AppendLine($e) }
}
[void]$sb.AppendLine("========================================================================")

$sb.ToString() | Out-File -LiteralPath $summaryPath -Encoding UTF8

# 控制台汇总输出
Write-Host ""
Write-Host "========================================================================" -ForegroundColor Cyan
Write-Host " 全部任务结束 | 状态: $overallStatus" -ForegroundColor $(if ($overallExitCode -ge 8 -or $allErrors.Count -gt 0) { "Red" } else { "Green" })
Write-Host " 总耗时       : $($overallSw.Elapsed.ToString('hh\:mm\:ss\.ff'))"
foreach ($r in $jobReports) {
    $c = if ($r.HasFailure) { "Red" } else { "Green" }
    $st = if ($r.HasFailure) { "失败/警告(RC=$($r.ExitCode), 错误=$($r.ErrorCount))" } else { "成功" }
    Write-Host ("   - [{0}] {1} -> {2} | {3} | 耗时 {4}" -f $r.Job.Name, $r.Job.Source, $r.Job.Target, $st, $r.Elapsed.ToString('hh\:mm\:ss\.ff')) -ForegroundColor $c
}
Write-Host " 总报告路径   : $summaryPath" -ForegroundColor Yellow
Write-Host " 总失败清单   : $allFailedPath" -ForegroundColor Yellow
Write-Host "========================================================================" -ForegroundColor Cyan

if ($allErrors.Count -gt 0) {
    Write-Host ""
    Write-Host "前 10 条错误预览：" -ForegroundColor Red
    $allErrors | Select-Object -First 10 | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
}

exit $overallExitCode