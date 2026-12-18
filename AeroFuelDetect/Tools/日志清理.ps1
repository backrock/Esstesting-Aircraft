# =============================================================================
# 日志清理（人工手动跑，不做定时、不做自动）
#
# 只删日志，不碰试验数据：
#   - 只动路径里带 \logs\ 的 *.log（Engine\logs、Serial\logs、Modbus\logs、Ui\logs）
#   - Ui\data 下的 xlsx / csv（试验数据、Excel、检测报告、曲线）一律不碰
#   - 其它目录里的 *.csv 一律不碰
#
# 规则：删掉最后写入时间早于“今天 - KeepDays”的日志文件，默认 5 天。
#   → 10MB 换新文件是程序自己在做（<部署目录>\Engine\config\core.json 的 log.max_mb = 10），
#     本脚本只负责把过期日志清掉，不切分、不新建、不改名。
#
# 用法：
#   .\日志清理与分卷.bat                       # 默认根目录、删 5 天以前
#   .\日志清理与分卷.ps1 -KeepDays 5 -WhatIf   # 只看要删哪些，不动手
#   .\日志清理与分卷.ps1 -Root 'E:\backup\esstesting\真机日志'
#
# 安全：正在被程序写的文件打不开 → 跳过并提示。
# =============================================================================
param(
    [string]$Root = 'D:\燃烧器上位机复刻版',
    [int]$KeepDays = 5,
    [switch]$WhatIf
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Root)) {
    Write-Host "[错误] 目录不存在：$Root" -ForegroundColor Red
    exit 2
}

function Test-ExclusiveOpen {
    param([string]$Path)
    try {
        $s = [System.IO.File]::Open($Path, 'Open', 'ReadWrite', 'None')
        $s.Close()
        return $true
    } catch {
        return $false
    }
}

$cut = (Get-Date).AddDays(-$KeepDays)
$logs = Get-ChildItem -LiteralPath $Root -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Extension -eq '.log' -and
            $_.FullName -match '[\\/]logs[\\/]' -and
            $_.LastWriteTime -lt $cut
        } |
        Sort-Object LastWriteTime

Write-Host ("根目录：{0}" -f $Root)
Write-Host ("规则：只删 \logs\ 下的 *.log，最后写入早于 {0}（今天-{1}天）" -f $cut.ToString('yyyy-MM-dd HH:mm'), $KeepDays)
Write-Host ("命中：{0} 个文件，合计 {1} MB" -f $logs.Count, [math]::Round((($logs | Measure-Object Length -Sum).Sum / 1MB), 1))
Write-Host ''

$del = 0
$delBytes = [int64]0
$skip = 0
foreach ($f in $logs) {
    $line = "{0}  {1,8} KB  {2}" -f $f.LastWriteTime.ToString('yyyy-MM-dd HH:mm'), [math]::Round($f.Length / 1KB), $f.FullName
    if ($WhatIf) { Write-Host "[计划删除] $line" -ForegroundColor Yellow; continue }
    if (-not (Test-ExclusiveOpen -Path $f.FullName)) {
        Write-Host "[跳过，正在被写入] $line" -ForegroundColor DarkYellow
        $skip++
        continue
    }
    Remove-Item -LiteralPath $f.FullName -Force
    $del++
    $delBytes += $f.Length
    Write-Host "[已删除] $line" -ForegroundColor Green
}

Write-Host ''
Write-Host '---------------- 汇总 ----------------'
Write-Host ("删除：{0} 个，{1} MB" -f $del, [math]::Round($delBytes / 1MB, 1))
Write-Host ("跳过：{0} 个" -f $skip)
if ($WhatIf) { Write-Host '（-WhatIf 模式：没有改动任何文件）' -ForegroundColor Cyan }
Write-Host '试验数据（Ui\data 下的 xlsx / csv）一个都没动。'
exit 0