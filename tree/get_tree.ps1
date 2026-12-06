param([string]$TargetPath)

$rootPath = [System.IO.Path]::GetFullPath($TargetPath)
$rootItem = Get-Item -LiteralPath $rootPath
$Exclude = @() # To exclude directories, change to: @('.git', 'node_modules', 'dist')

$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add("$($rootItem.Name.TrimEnd('\'))/")

$script:dirCount = 0
$script:fileCount = 0

function Build-Tree {
    param([string]$CurrentPath, [int]$Depth)

    $indent = "    " * $Depth
    $items = @(Get-ChildItem -LiteralPath $CurrentPath -ErrorAction SilentlyContinue |
        Where-Object { $Exclude -notcontains $_.Name } |
        Sort-Object { -not $_.PSIsContainer }, Name)

    foreach ($item in $items) {
        if ($item.PSIsContainer) {
            $script:dirCount++
            $isLink = [bool]$item.LinkType
            if ($isLink) {
                $lines.Add("$indent$($item.Name)/ [Link]")
            } else {
                $lines.Add("$indent$($item.Name)/")
                Build-Tree -CurrentPath $item.FullName -Depth ($Depth + 1)
            }
        } else {
            $script:fileCount++
            $lines.Add("$indent$($item.Name)")
        }
    }
}

Write-Host "Scanning: $rootPath" -ForegroundColor Cyan
Build-Tree -CurrentPath $rootPath -Depth 1

Set-Clipboard -Value ($lines -join "`r`n")
Write-Host "Copied to clipboard ($script:dirCount folders, $script:fileCount files)" -ForegroundColor Green
Start-Sleep -Milliseconds 1200