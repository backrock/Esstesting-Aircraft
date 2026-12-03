param(
    [Parameter(Mandatory = $true)][string]$Csv,
    [Parameter(Mandatory = $true)][string]$Out,
    [string]$Template,
    [string]$IniPath
)

# Fills the old program's 检测报告.xlsx from a 17-column report CSV, exactly the
# cell map the old Form1D.cs Button1_Click used (Form1D.cs:1900..1964).
#
#   Sheets(2) = 原始数据 : the whole CSV block is pasted at A2
#   Sheets(1) = 试验报告 : one cell per field (see $cells below)
#
# Requires Excel (the site has Office installed). Nothing here writes to the
# template file: it is opened, filled and saved under a new name.

$ErrorActionPreference = 'Stop'
trap {
    Write-Output ("FAILED at line " + $_.InvocationInfo.ScriptLineNumber + " : " + $_.Exception.Message)
    exit 1
}

function Read-IniParams([string]$path) {
    $map = @{}
    if (-not $path -or -not (Test-Path -LiteralPath $path)) { return $map }
    # IniSetting.ini is GBK; PowerShell 7's -Encoding Default would decode it as
    # UTF-8 and turn every Chinese value into mojibake.
    $enc = [System.Text.Encoding]::GetEncoding(936)
    $lines = [System.IO.File]::ReadAllLines($path, $enc)
    $inParam = $false
    foreach ($line in $lines) {
        $t = $line.Trim()
        if ($t -match '^\[(.+)\]$') { $inParam = ($matches[1] -eq 'Parameter'); continue }
        if ($inParam -and $t -match '^([^=]+)=(.*)$') { $map[$matches[1].Trim()] = $matches[2].Trim() }
    }
    return $map
}

function Average {
    param($rows, [string]$prop, [int]$from, [int]$to)
    $sum = 0.0; $n = 0
    for ($i = $from; $i -le $to; $i++) {
        $v = $rows[$i].PSObject.Properties[$prop].Value
        if ($null -eq $v -or "$v" -eq '') { continue }
        $sum += [double]$v; $n++
    }
    if ($n -eq 0) { return 0.0 }
    return $sum / $n
}

if (-not $Template) { $Template = Join-Path $PSScriptRoot '检测报告.xlsx' }
if (-not (Test-Path -LiteralPath $Template)) { throw "template not found: $Template" }
if (-not (Test-Path -LiteralPath $Csv)) { throw "csv not found: $Csv" }

$headers = @('TDATE', 'Time', 'T1', 'T2', 'T3', 'T4', 'T5', 'T6', 'T7',
             'T进口水温', 'T出口水温', '水L/min', 'W', 'KW/M2', 'KPA', 'T液体温度', '液体流量L/min')
$cols = $headers.Count

$rows = @(Import-Csv -LiteralPath $Csv -Encoding UTF8)
if ($rows.Count -lt 1) { throw "csv has no data rows: $Csv" }
$n = [int]$rows.Count

# --- 试验前 / 试验后分段 ------------------------------------------------------
# The old program did not average "the first 20%": inside the temperature /
# heat-flow calibration stages it summed only ticks 121..300 (LabelJS2/JS3/JS5/
# JS6 > 120, stop at 300) and divided by the tick count — Form1D.cs:1389..1417
# (stage 3, T1..T7 -> PJT), :1437..1499 (stage 5, water -> PJTH / HOTA1 and
# stage 7 -> PJTHB / HOTAB1) and :1523..1551 (stage 11, T1..T7 -> PJTB).
#
# The CSV's 18th column carries that stage number. When every row says 0 (no
# stage machine has run yet) the old 20% approximation is used instead, so a
# report can still be produced.
$stageCol = '阶段'
$hasStage = ($rows[0].PSObject.Properties.Name -contains $stageCol)

# Mean of $prop over the rows of one stage, skipping the first $skip ticks.
# $null => that stage is not in this file, caller falls back to the 20% window.
function StageAvg {
    param($rows, [string]$prop, [int]$stage, [int]$skip = 120)
    if (-not $hasStage) { return $null }
    $sel = @($rows | Where-Object {
        $v = $_.PSObject.Properties[$stageCol].Value
        $null -ne $v -and ("$v").Trim() -eq "$stage"
    })
    if ($sel.Count -le $skip) { return $null }
    return (Average $sel $prop $skip ($sel.Count - 1))
}

# 20% window, used for any segment the stages do not cover.
$seg = [int]($n * 0.2)
if ($seg -lt 3) { $seg = 3 }
if (($seg * 2) -gt $n) { $seg = [int]($n / 2) }
if ($seg -lt 1) { $seg = 1 }

# A2 gets the DATA rows only: the template's row 1 already carries the header
# (the old CSVTo2DArray skipped the CSV header before pasting at A2). Only the
# first 17 columns go in — column 18 (阶段) stays in the CSV file.
$data = New-Object 'object[,]' $n, $cols
for ($i = 0; $i -lt $n; $i++) {
    for ($c = 0; $c -lt $cols; $c++) {
        $v = $rows[$i].PSObject.Properties[$headers[$c]].Value
        if ($null -eq $v) { $v = '' }
        $data[$i, $c] = "$v"
    }
}

$ini = Read-IniParams $IniPath
function IniOr([string]$key, [string]$dflt) { if ($ini.ContainsKey($key) -and $ini[$key] -ne '') { return $ini[$key] } return $dflt }

$sec = @{
    name = '样品名称'; spec = '规格型号'; dev = '设备编号'; rpt = '报告编号'
    basis = '检测依据'; ambT = '环境温度'; ambH = '环境湿度'; fuel = '燃油类型'; date = '检测日期'
    fireMin = '防火时间min'; airflow = '气流速度'; pipe = '管道内径'; vibHz = '振动频率'
    vibAmp = '振幅'; accel = '加速度'; pFluid = '流体压力'; qFluid = '流体流量'
    tFluid = '流体温度'; qWater = '水流速率'
}

# ---- 段均值：先按旧工程的阶段算，缺阶段再退回前后 20% ----
function PreAvg([string]$prop) {
    $v = StageAvg $rows $prop 3
    if ($null -eq $v) { return (Average $rows $prop 0 ($seg - 1)) }
    return $v
}
function PostAvg([string]$prop) {
    $v = StageAvg $rows $prop 11
    if ($null -eq $v) { return (Average $rows $prop ($n - $seg) ($n - 1)) }
    return $v
}
function WaterPre([string]$prop) {
    $v = StageAvg $rows $prop 5
    if ($null -eq $v) { return (Average $rows $prop 0 ($seg - 1)) }
    return $v
}
function WaterPost([string]$prop) {
    $v = StageAvg $rows $prop 7
    if ($null -eq $v) { return (Average $rows $prop ($n - $seg) ($n - 1)) }
    return $v
}

$coef = [double](IniOr 'SCANSHUC18' '227')
$preIn = WaterPre 'T进口水温'
$preOut = WaterPre 'T出口水温'
$postIn = WaterPost 'T进口水温'
$postOut = WaterPost 'T出口水温'
$mode = if ($hasStage -and ($null -ne (StageAvg $rows 'T1' 3))) { "per-stage (3/5/7/11, skip first 120 ticks)" } else { "20% window (no stage column)" }

$cells = @{}
$cells['B2']  = IniOr 'SCANSHUC1'  ''
$cells['G2']  = IniOr 'SCANSHUC2'  ''
$cells['I2']  = [string][Math]::Floor([double]$rows[$n - 1].'Time' / 60.0)
$cells['B3']  = IniOr 'SCANSHUC3'  ''
$cells['G3']  = IniOr 'SCANSHUC4'  ''
$cells['I3']  = IniOr 'SCANSHUC5'  ''
$cells['B4']  = IniOr 'SCANSHUC6'  ''
$cells['G4']  = IniOr 'SCANSHUC7'  ''
$cells['I4']  = IniOr 'SCANSHUC10' ''
$cells['B5']  = IniOr 'SCANSHUC8'  ''
$cells['G5']  = IniOr 'SCANSHUC9'  ''
$cells['B7']  = '水平'
$cells['G7']  = IniOr 'SCANSHUC21' ''
$cells['B8']  = IniOr 'SCANSHUC23' ''
$cells['E8']  = IniOr 'SCANSHUC24' ''
$cells['G8']  = IniOr 'SCANSHUC25' ''
$cells['B9']  = IniOr 'SCANSHUC22' ''
$cells['E9']  = IniOr 'SCANSHUC26' ''
$cells['G9']  = IniOr 'SCANSHUC27' ''
$cells['I9']  = IniOr 'SCANSHUC28' ''
$cells['B10'] = IniOr 'SCANSHUC29' ''
$cells['E10'] = '{0:F1}' -f $preIn
# The old cell carried TextBox11 = PJTH2 + 11 in fallback mode; the CSV's 出口水温
# already contains that +11 when it is a fallback value, so no second bias here.
$cells['G10'] = '{0:F1}' -f $preOut
$cells['D11'] = '{0:F1}' -f ($coef * ($preOut - $preIn))
$cells['G11'] = 0

$pre = @('B14', 'D14', 'E14', 'F14', 'G14', 'H14', 'I14')
for ($i = 0; $i -lt 7; $i++) {
    $cells[$pre[$i]] = '{0:F1}' -f (PreAvg "T$($i + 1)")
}
# PJT8 = mean of PJT2..PJT6 (Form1D.cs:1407)
$pw = @()
for ($i = 1; $i -lt 6; $i++) { $pw += [double]$cells[$pre[$i]] }
$cells['F15'] = '{0:F1}' -f (($pw | Measure-Object -Average).Average)

$cells['D16'] = '{0:F1}' -f ($coef * ($postOut - $postIn))
$cells['G16'] = 0

$post = @('B19', 'D19', 'E19', 'F19', 'G19', 'H19', 'I19')
for ($i = 0; $i -lt 7; $i++) {
    $cells[$post[$i]] = '{0:F1}' -f (PostAvg "T$($i + 1)")
}
$pw2 = @()
for ($i = 1; $i -lt 6; $i++) { $pw2 += [double]$cells[$post[$i]] }
$cells['F20'] = '{0:F1}' -f (($pw2 | Measure-Object -Average).Average)

$xl = New-Object -ComObject Excel.Application
$xl.Visible = $false
$xl.DisplayAlerts = $false
$wb = $null
try {
    $wb = $xl.Workbooks.Open($Template, 0, $true)
    $wsData = $wb.Worksheets.Item(2)
    $wsData.Range('A2').Resize($n, $cols).Value2 = $data

    $wsRpt = $wb.Worksheets.Item(1)
    foreach ($cell in $cells.Keys) {
        $wsRpt.Range($cell).Value2 = $cells[$cell]
    }

    if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Force }
    $outDir = Split-Path -Parent $Out
    if ($outDir -and -not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
    $wb.SaveAs($Out, 51)     # 51 = xlOpenXMLWorkbook (.xlsx)
    $wb.Close($false)
    $wb = $null
    Write-Output "report written: $Out  rows=$n  $mode"
}
finally {
    if ($wb) { try { $wb.Close($false) } catch {} }
    $xl.Quit()
    [System.Runtime.InteropServices.Marshal]::ReleaseComObject($xl) | Out-Null
    [GC]::Collect()
}
