param(
    [Parameter(Mandatory = $true)][string]$Csv,
    [Parameter(Mandatory = $true)][string]$Out,
    [string]$Template,
    [string]$IniPath,
    [string]$BasicInfoJson,
    [string]$TestInfoJson,
    [string]$AvgJson,
    [string]$Mode = 'sample'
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
# 命令行单跑时：不给 -IniPath / -Template 就按脚本自己所在目录找，BAT 里不用写中文路径。
if (-not $IniPath) { $IniPath = Join-Path $PSScriptRoot 'IniSetting.ini' }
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
    param($rows, [string]$prop, [int]$from, [int]$to, [switch]$SkipZero)
    $sum = 0.0; $n = 0
    for ($i = $from; $i -le $to; $i++) {
        $v = $rows[$i].PSObject.Properties[$prop].Value
        if ($null -eq $v -or "$v" -eq '') { continue }
        $d = [double]$v
        # -SkipZero：0 按现场口径算“假值”，不参与平均（热流校准报告用）；
        # 其它报告（检测报告模板）保持旧口径，0 照常参与。
        if ($SkipZero -and $d -eq 0) { continue }
        $sum += $d; $n++
    }
    if ($n -eq 0) { if ($SkipZero) { return $null } return 0.0 }
    return $sum / $n
}

if (-not (Test-Path -LiteralPath $Csv)) { throw "csv not found: $Csv" }

$headers = @('TDATE', 'Time', 'T1', 'T2', 'T3', 'T4', 'T5', 'T6', 'T7',
             'T进口水温', 'T出口水温', '水L/min', 'W', 'KW/M2', 'KPA', 'T流体温度', '液体流量L/min')
$cols = $headers.Count

$rows = @(Import-Csv -LiteralPath $Csv -Encoding UTF8)
$n = [int]$rows.Count

# 热电偶校准 / 热流校准 / 样品数据表：只出本页对应的简表，不套 17 列检测报告模板。
# 第一列统一是“时间”（日期 + 时刻），与界面表格的“测试时间”一致。
if ($Mode -eq 'thermo' -or $Mode -eq 'heat' -or $Mode -eq 'data') {
    switch ($Mode) {
        'thermo' {
            $fields = @('T1', 'T2', 'T3', 'T4', 'T5', 'T6', 'T7')   # 平均列单独算
            $heads = @('1#热电偶，℃', '2#热电偶，℃', '3#热电偶，℃', '4#热电偶，℃',
                       '5#热电偶，℃', '6#热电偶，℃', '7#热电偶，℃', '热电偶平均值，℃')
        }
        'heat' {
            $fields = @('T进口水温', 'T出口水温', '水L/min', 'W', 'KW/M2', 'KPA', 'T流体温度', '液体流量L/min')
            $heads = @('进口水温，℃', '出口水温，℃', '水流量，L/min', '热流速率，W', '热通量，kW/m2',
                       '流体压力，kPa', '流体温度，℃', '流体流量，L/min')
        }
        'data' {
            $fields = @('T1', 'T2', 'T3', 'T4', 'T5', 'T6', 'T7',
                        'T进口水温', 'T出口水温', '水L/min', 'W', 'KW/M2', 'KPA', 'T流体温度', '液体流量L/min')
            $heads = @('1#热电偶，℃', '2#热电偶，℃', '3#热电偶，℃', '4#热电偶，℃',
                       '5#热电偶，℃', '6#热电偶，℃', '7#热电偶，℃',
                       '进口水温，℃', '出口水温，℃', '水流量，L/min', '热流速率，W', '热通量，kW/m2',
                       '流体压力，kPa', '流体温度，℃', '流体流量，L/min')
        }
    }

    $xl = New-Object -ComObject Excel.Application
    $xl.Visible = $false
    $xl.DisplayAlerts = $false
    $wb = $null
    try {
        $wb = $xl.Workbooks.Add()
        $ws = $wb.Worksheets.Item(1)
        $ws.Name = switch ($Mode) { 'thermo' { '热电偶校准' } 'heat' { '热流校准' } default { '试验数据' } }

        $ws.Cells.Item(1, 1).Value2 = '时间'
        for ($c = 0; $c -lt $heads.Count; $c++) {
            $ws.Cells.Item(1, $c + 2).Value2 = $heads[$c]
        }
        $ws.Rows.Item(1).Font.Bold = $true
        # 时间列按文本写（否则 Excel 自动转成日期序列号，看着像 46364.417）
        $ws.Columns.Item(1).NumberFormat = '@'

        for ($i = 0; $i -lt $n; $i++) {
            # CSV 里带 Note 的行是分段标记（“—— 热电偶校准段 ——”），整行只写这一句文字，
            # 加底色加粗，导出后一眼能看出哪段是热电偶、哪段是热流。
            $noteProp = $rows[$i].PSObject.Properties['Note']
            if ($noteProp -and ("$($noteProp.Value)".Trim() -ne '')) {
                $cell = $ws.Cells.Item($i + 2, 1)
                $cell.Value2 = "$($noteProp.Value)"
                $cell.Font.Bold = $true
                $span = $ws.Range($ws.Cells.Item($i + 2, 1), $ws.Cells.Item($i + 2, $fields.Count + 2))
                $span.Interior.Color = 14676991   # #FFF3DF（BGR）
                continue
            }
            $clock = if ($rows[$i].PSObject.Properties.Name -contains 'Clock') { $rows[$i].Clock } else { "$($rows[$i].Time)" }
            $ws.Cells.Item($i + 2, 1).Value2 = ("$($rows[$i].TDATE) $clock").Trim()
            for ($c = 0; $c -lt $fields.Count; $c++) {
                $v = $rows[$i].PSObject.Properties[$fields[$c]].Value
                if ($null -eq $v) { $v = '' }
                if ("$v" -ne '') { $ws.Cells.Item($i + 2, $c + 2).Value2 = [double]$v }
            }
            # 热电偶平均值 = (T2+T3+T4+T5+T6)/5，紧跟第 7 个热电偶的下一列
            if ($Mode -eq 'thermo') {
                $sum = 0.0; $cnt = 0
                foreach ($f in @('T2', 'T3', 'T4', 'T5', 'T6')) {
                    $v = $rows[$i].PSObject.Properties[$f].Value
                    if ($null -eq $v -or "$v" -eq '') { continue }
                    $sum += [double]$v; $cnt++
                }
                if ($cnt -gt 0) { $ws.Cells.Item($i + 2, $fields.Count + 2).Value2 = ('{0:F1}' -f ($sum / $cnt)) }
            }
        }
        $ws.Columns.AutoFit() | Out-Null

        $outDir = Split-Path -Parent $Out
        if ($outDir -and -not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
        if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Force }
        $wb.SaveAs($Out, 51)
        $wb.Close($false)
        $wb = $null
        Write-Output "table written: $Out  rows=$n  mode=$Mode"
    }
    finally {
        if ($wb) { try { $wb.Close($false) } catch {} }
        $xl.Quit()
        [System.Runtime.InteropServices.Marshal]::ReleaseComObject($xl) | Out-Null
        [GC]::Collect()
    }
    exit 0
}

# ---------------------------------------------------------------------------
# 热流校准报告（mode = heatreport）
#   一张“试验报告”页（基本信息 + 各项平均值 + 进口/出口水温两条曲线）
#   一张“原始数据”页（时间 + 进口水温/出口水温/水流量/热流速率/热通量/流体压力/流体温度/流体流量）
#   不含任何热电偶：既没有 T1~T7 列，也没有 7 个热电偶平均值。
#   本报告直接从 CSV 生成，不套 检测报告.xlsx 模板（模板里那套热电偶列位用不上）。
# ---------------------------------------------------------------------------
if ($Mode -eq 'heatreport') {
    $fields = @('T进口水温', 'T出口水温', '水L/min', 'W', 'KW/M2', 'KPA', 'T流体温度', '液体流量L/min')
    $heads = @('进口水温，℃', '出口水温，℃', '水流量，L/min', '热流速率，W', '热通量，kW/m2',
               '流体压力，kPa', '流体温度，℃', '流体流量，L/min')

    $ini = Read-IniParams $IniPath
    if ($BasicInfoJson) {
        $basic = $BasicInfoJson | ConvertFrom-Json
        foreach ($p in $basic.PSObject.Properties) { $ini[$p.Name] = "$($p.Value)".Trim() }
    }
    function IniOr([string]$key, [string]$dflt) { if ($ini.ContainsKey($key) -and $ini[$key] -ne '') { return $ini[$key] } return $dflt }

    # 各项平均值：只统计报告表格里的行（燃烧满 120 秒之后的行，由 WPF 决定）；
    # 0 是假值，不参与平均，整列没有效值就留空（返回 $null）。
    $avg = @{}
    foreach ($f in $fields) { $avg[$f] = Average $rows $f 0 ($n - 1) -SkipZero }

    $fireSec = IniOr 'SCANSHUC40' '300'
    $hasSec = ($n -gt 0) -and ($rows[0].PSObject.Properties.Name -contains 'Sec')
    $burnMin = if ($hasSec) { [double]$rows[$n - 1].'Sec' / 60.0 } else { [double]$n / 60.0 }

    $xl = New-Object -ComObject Excel.Application
    $xl.Visible = $false
    $xl.DisplayAlerts = $false
    $wb = $null
    try {
        $wb = $xl.Workbooks.Add()
        # 两张表：第 1 页“热流校准报告”（抬头 + 基本信息 + 各项平均值 + 曲线），
        # 第 2 页“原始数据”（测点表，燃烧满 120 秒之后每秒一条，不含热电偶）。
        $ws = $wb.Worksheets.Item(1)
        $ws.Name = '热流校准报告'
        $wsData = $wb.Worksheets.Add()
        $wsData.Name = '原始数据'
        $ws.Move($wb.Worksheets.Item(1))        # 报告页排第一，原始数据页第二
        $ws.Activate()

        # ---- 试验报告页：版式照旧工程“检测报告”——带边框的表格 + 下方曲线 ----
        # 字体统一宋体 10（老报告就是这个字号，标签加粗、数值不加粗，别用默认 Calibri 11 显得又黑又重）
        $ws.Cells.Font.Name = '宋体'
        $ws.Cells.Font.Size = 10
        $ws.Range('A1:H1').Merge()
        $ws.Cells.Item(1, 1).Value2 = '热流校准报告'
        $ws.Cells.Item(1, 1).Font.Size = 14
        $ws.Cells.Item(1, 1).Font.Bold = $true
        $ws.Cells.Item(1, 1).HorizontalAlignment = -4108
        $ws.Rows.Item(1).RowHeight = 24

        # 试验边界条件九项：只认 WPF 界面手填值（与检测报告同一套 SCANSHUC21~29）
        $ti = @{}
        if ($TestInfoJson) {
            $tip = $TestInfoJson | ConvertFrom-Json
            foreach ($p in $tip.PSObject.Properties) { $ti[$p.Name] = "$($p.Value)".Trim() }
        }
        # 界面传了就用界面的；命令行单跑没有界面值，回落 IniSetting.ini（跟老报告同一组数）
        function TiOr([string]$key) { if ($ti.ContainsKey($key) -and $ti[$key] -ne '') { return $ti[$key] } return (IniOr $key '') }

        # 基本信息：标签一格 + 值跨列，跟检测报告一样的分组
        # 不要整块设成文本格式：数字塞进文本格会被 Excel 打上“以文本形式存储的数字”绿三角。
        # 数值能解析成数字就按数字写，只有 样品名称/规格型号 这类才留文本。（新表本身是常规格式，不用再设）
        function WriteVal([string]$addr, $val) {
            $t = "$val".Trim()
            if ($t -eq '') { return }
            $d = 0.0
            if ([double]::TryParse($t, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$d)) {
                # 数值走 .Value（Variant）：这台 Office 上 .Value2 传 Double 会报 “cast Double to String”
                $ws.Range($addr).Value = $d
            } else {
                $ws.Range($addr).Value2 = $t
            }
        }
        $head3 = @(
            @('A2', '样品名称', 'B2:C2', (IniOr 'SCANSHUC1' '')),
            @('D2', '规格型号', 'E2', (IniOr 'SCANSHUC3' '')),
            @('F2', '设备编号', 'G2:H2', (IniOr 'SCANSHUC6' '')),
            @('A3', '报告编号', 'B3:C3', (IniOr 'SCANSHUC8' '')),
            @('D3', '检测日期', 'E3', (IniOr 'SCANSHUC9' '')),
            @('F3', '燃烧时长 min', 'G3:H3', ([string][Math]::Round($burnMin, 1))),
            @('A4', '防火时间 min', 'B4:C4', ([string][Math]::Round(([double]$fireSec / 60.0), 1))),
            @('D4', '报告数据行数', 'E4', ([string]$n))
        )
        foreach ($p in $head3) {
            $ws.Range($p[0]).Merge()
            $ws.Range($p[2]).Merge()
            $ws.Range($p[0]).Value2 = $p[1]
            $ws.Range($p[0]).Font.Bold = $true
            $ws.Range($p[0]).HorizontalAlignment = -4108
            $v = "$($p[3])".Trim()
            if ($v -ne '') { WriteVal $p[2] $v }
            $ws.Range($p[2]).Font.Bold = $false
            $ws.Range($p[2]).HorizontalAlignment = -4108
        }

        # 检测信息：老报告第二块，九项边界条件（没有值就留空）
        $ws.Range('A6:H6').Merge()
        $ws.Range('A6').Value2 = '检测信息'
        $ws.Range('A6').Font.Bold = $true
        $ws.Range('A6').HorizontalAlignment = -4108
        $ws.Range('A6:H6').Interior.Color = 15921906   # #F2F2F2 浅灰，别用米色压得太重
        $info = @(
            @('A7', '燃烧器方向', 'B7:C7', '水平', 'D7', '气流速度 m/s', 'E7:F7', (TiOr 'SCANSHUC21'), 'G7', '加速度 g', 'H7', (TiOr 'SCANSHUC25')),
            @('A8', '振动频率 Hz', 'B8:C8', (TiOr 'SCANSHUC23'), 'D8', '振幅 mm', 'E8:F8', (TiOr 'SCANSHUC24'), 'G8', '管道内径 mm', 'H8', (TiOr 'SCANSHUC22')),
            @('A9', '流体压力 kPa', 'B9:C9', (TiOr 'SCANSHUC26'), 'D9', '流体流量 L/min', 'E9:F9', (TiOr 'SCANSHUC27'), 'G9', '流体温度 ℃', 'H9', (TiOr 'SCANSHUC28'))
        )
        foreach ($p in $info) {
            # 每条 12 项：标签地址、标签文字、值地址、值 —— 三段一组
            for ($k = 0; $k -lt 12; $k += 4) {
                $ws.Range($p[$k]).Value2 = $p[$k + 1]
                $ws.Range($p[$k]).Font.Bold = $true
                $ws.Range($p[$k]).HorizontalAlignment = -4108
                $ws.Range($p[$k + 2]).Merge()
                $v = "$($p[$k + 3])".Trim()
                if ($v -ne '') { WriteVal $p[$k + 2] $v }
                $ws.Range($p[$k + 2]).Font.Bold = $false
                $ws.Range($p[$k + 2]).HorizontalAlignment = -4108
            }
        }        # 第四行：水流速率（热流校准唯一必填的边界条件）
        $ws.Range('A10').Value2 = '水流速率 L/min'
        $ws.Range('A10').Font.Bold = $true
        $ws.Range('A10').HorizontalAlignment = -4108
        $ws.Range('B10:C10').Merge()
        WriteVal 'B10:C10' (TiOr 'SCANSHUC29')
        $ws.Range('B10:C10').HorizontalAlignment = -4108
        $ws.Range('D10:H10').Merge()

        # 各测点平均值（燃烧满 120 秒之后的行；0 是假值，不参与平均，整列没有效值留空）
        $ws.Range('A12:H12').Merge()
        $ws.Range('A12').Value2 = '各测点平均值'
        $ws.Range('A12').Font.Bold = $true
        $ws.Range('A12').HorizontalAlignment = -4108
        $ws.Range('A12:H12').Interior.Color = 15921906
        for ($c = 0; $c -lt $heads.Count; $c++) {
            $colLetter = [char](65 + $c)
            $hc = $ws.Range("${colLetter}13")
            $hc.Value2 = $heads[$c]
            $hc.Font.Bold = $true
            $hc.WrapText = $true
            $hc.HorizontalAlignment = -4108
            $av = $avg[$fields[$c]]
            if ($null -ne $av) {
                $vc = $ws.Range("${colLetter}14")
                $vc.Value2 = ('{0:F2}' -f [double]$av)
                $vc.HorizontalAlignment = -4108
            }
        }

        # 边框（老报告的口气）：基本信息、检测信息、平均值表三块各自拉满格线
        foreach ($rngAddr in @('A2:H4', 'A7:H10', 'A12:H14')) {
            $b = $ws.Range($rngAddr).Borders
            $b.LineStyle = 1
            $b.Weight = 2
        }
        # A 列标签靠左，值区居中，标题带底色，行高统一
        $ws.Rows.Item(6).RowHeight = 18
        $ws.Rows.Item(12).RowHeight = 18
        $ws.Rows.Item(13).RowHeight = 28
        $ws.Rows.Item(14).RowHeight = 22
        for ($c = 1; $c -le 9; $c++) { $ws.Columns.Item($c).ColumnWidth = 12 }
        $ws.Columns.Item(1).ColumnWidth = 14
        # ---- 原始数据页（报告表格：测点表；不许含热电偶）----
        # A 列“测试秒”（1 开始，曲线 X 轴直接就是这个秒数），B~I 8 个物理量，J 列“记录时刻”。
        # 空值和 0 都写空单元格（0 是假值，不留 0 误导人，也不让曲线从 0 起跳）。
        $wsData.Range('A1').Value2 = '测试秒，s'
        for ($c = 0; $c -lt $heads.Count; $c++) { $wsData.Range([string]::Format("{0}1", [char](66 + $c))).Value2 = $heads[$c] }
        $wsData.Range('J1').Value2 = '记录时刻'
        $wsData.Rows.Item(1).Font.Bold = $true
        $wsData.Rows.Item(1).WrapText = $true
        $wsData.Rows.Item(1).RowHeight = 34
        $wsData.Columns.Item(10).NumberFormat = '@'
        # 逐格写：整块 Variant（object[,]）写入在这台 Office + PS7 上会随机报 “Specified cast is not valid”，
        # 单格写稳（582×10 格，几秒的事）。空值、0 都不写，留空格。
        for ($i = 0; $i -lt $n; $i++) {
            $r = $i + 2
            $wsData.Cells.Item($r, 1).Value2 = [double]($i + 1)      # A 列：测试秒 1..n
            for ($c = 0; $c -lt $fields.Count; $c++) {
                $v = $rows[$i].PSObject.Properties[$fields[$c]].Value
                if ($null -ne $v -and "$v" -ne '' -and [double]$v -ne 0) {
                    $wsData.Cells.Item($r, $c + 2).Value2 = [double]$v
                }
            }
            $clock = if ($rows[$i].PSObject.Properties.Name -contains 'Clock') { $rows[$i].Clock } else { "$($rows[$i].Time)" }
            $wsData.Cells.Item($r, ($heads.Count + 2)).Value2 = ("$($rows[$i].TDATE) $clock").Trim()
        }
        $wsData.Columns.Item(1).ColumnWidth = 10
        for ($c = 2; $c -le $heads.Count + 1; $c++) { $wsData.Columns.Item($c).ColumnWidth = 13 }
        $wsData.Columns.Item(10).ColumnWidth = 22

        # ---- 曲线：进口水温 / 出口水温两条折线（不画热电偶），跟在老报告一样贴在下边 ----
        #   第 2 个参数 4 = xlLine（折线；传 -4109 会落成柱状），
        #   SetSourceData 第 2 个参数 2 = xlColumns，按列拆。
        #   数据源只取 B:C 两列，A 列测试秒显式设成分类轴（A 是数值，一起绑会多出一条“测试秒”）。
        $ws.Range('A16:H16').Merge()
        $ws.Range('A16').Value2 = '进口 / 出口水温 曲线'
        $ws.Range('A16').Font.Bold = $true
        $ws.Range('A16').HorizontalAlignment = -4108
        $ws.Range('A16:H16').Interior.Color = 15921906
        $ws.Rows.Item(16).RowHeight = 18

        # ---- 绘图数据：每 5 秒一个块均值，放隐藏表“曲线数据” ----
        #   1 秒 1 点的原始波形，582 点摊到 600pt 宽的图上，不管直线还是平滑线都还是“皱”的；
        #   绘图降到 5 秒一个点（约 116 点）波形才顺。报告表格和第 2 页仍是 1 秒原值，不受影响。
        #   0 是假值，不参与块均值；整块没值就留空，曲线断开而不是掉到 0。
        # 步长按数据量自适应：短数据（几十行）用原值画，别被均值压成一条直线
        $stepSec = if ($n -le 120) { 1 } elseif ($n -le 400) { 5 } else { 10 }
        $mPts = [int][Math]::Ceiling($n / $stepSec)
        $cv = New-Object 'object[,]' $mPts, 3
        for ($i = 0; $i -lt $mPts; $i++) {
            $s0 = $i * $stepSec
            $s1 = [Math]::Min($n - 1, $s0 + $stepSec - 1)
            $sum1 = 0.0; $c1 = 0; $sum2 = 0.0; $c2 = 0
            for ($k = $s0; $k -le $s1; $k++) {
                $v = $rows[$k].PSObject.Properties['T进口水温'].Value
                if ($null -ne $v -and "$v" -ne '' -and [double]$v -ne 0) { $sum1 += [double]$v; $c1++ }
                $v = $rows[$k].PSObject.Properties['T出口水温'].Value
                if ($null -ne $v -and "$v" -ne '' -and [double]$v -ne 0) { $sum2 += [double]$v; $c2++ }
            }
            $cv[$i, 0] = [double]($s1 + 1)
            $cv[$i, 1] = if ($c1 -gt 0) { [double]($sum1 / $c1) } else { $null }
            $cv[$i, 2] = if ($c2 -gt 0) { [double]($sum2 / $c2) } else { $null }
        }
        $wsCurve = $wb.Worksheets.Add()
        $wsCurve.Name = '曲线数据'
        $wsCurve.Range('A1').Value2 = '秒'
        $wsCurve.Range('B1').Value2 = $heads[0]
        $wsCurve.Range('C1').Value2 = $heads[1]
        # 逐格写（同原始数据页，整块 Variant 写在这台 Office 上不稳）
        for ($i = 0; $i -lt $mPts; $i++) {
            $r = $i + 2
            $wsCurve.Cells.Item($r, 1).Value2 = [double]$cv[$i, 0]
            if ($null -ne $cv[$i, 1]) { $wsCurve.Cells.Item($r, 2).Value2 = [double]$cv[$i, 1] }
            if ($null -ne $cv[$i, 2]) { $wsCurve.Cells.Item($r, 3).Value2 = [double]$cv[$i, 2] }
        }
        $wsCurve.Visible = 0        # 隐藏表，只给图表当数据源，不占标签页
        $wsCurve.Move($wsData) | Out-Null   # 排到最后，报告页必须留在第一

        # 散点图给源数据要连 A 列（秒）一起给：Excel 会把第一列当 X，后面两列各成一条系列；
        # 只给 B:C 会被当成“一条 X+Y”，最后只剩一条“出口水温”。
        $rngChart = $wsCurve.Range([string]::Format("A1:C{0}", $mPts + 1))
        $rngXAxis = $wsCurve.Range([string]::Format("A2:A{0}", $mPts + 1))
        $chartTop = $ws.Range('A17').Top
        $chartLeft = $ws.Range('A1').Left
        # 图宽正好等于 A1:H1 的表宽，别超出表格右边线（超出去会被打印/导出裁掉图例）
        $chartW = [double]$ws.Range('A1:H1').Width
        $shp = $ws.Shapes.AddChart2(-1, 73, $chartLeft, $chartTop, $chartW, 360)   # 73 = 平滑散点线、无点标记
        $ch = $shp.Chart
        $ch.SetSourceData($rngChart, 2)
        # 线要细（默认 2.25 太粗）、不要点标记、不光滑（光滑会吃掉真实抖动）
        for ($si = 1; $si -le $ch.SeriesCollection().Count; $si++) {
            $sr = $ch.SeriesCollection($si)
            $sr.XValues = $rngXAxis
            try {
                $sr.Format.Line.Weight = 1.25
                $sr.MarkerStyle = -4142
                $sr.Smooth = $true      # 平滑线：1 秒 1 点的高频抖动直接连折线看着“皱”，用平滑线走贝塞尔
            } catch {}
        }
        $ch.HasTitle = $true
        $ch.ChartTitle.Text = '进口 / 出口水温'
        try { $ch.ChartTitle.Font.Size = 10; $ch.ChartTitle.Font.Bold = $true } catch {}
        $ch.Axes(1).HasTitle = $true
        $ch.Axes(1).AxisTitle.Text = '测试时间 (s)'
        $ch.Axes(2).HasTitle = $true
        $ch.Axes(2).AxisTitle.Text = '℃'
        try { $ch.Axes(1).AxisTitle.Font.Size = 9 } catch {}
        try { $ch.Axes(2).AxisTitle.Font.Size = 9 } catch {}
        # X 轴（散点图的 X 是数值轴）：1 秒到最后，每 50 秒一个刻度
        $xUnit = if ($n -le 120) { 10 } else { 50 }
        try { $ch.Axes(1).TickLabelPosition = -4134 } catch {}
        try { $ch.Axes(1).MajorTickMark = -4132 } catch {}
        try { $ch.Axes(1).TickLabels.Font.Size = 8 } catch {}
        try { $ch.Axes(1).TickLabels.Font.Name = '宋体' } catch {}
        try { $ch.Axes(1).TickLabels.Font.Color = 0 } catch {}
        try {
            $ch.Axes(1).MinimumScale = 1
            $ch.Axes(1).MaximumScale = [double]$n
            $ch.Axes(1).MajorUnit = $xUnit
        } catch {}
        try { $ch.Axes(1).HasMajorGridlines = $false } catch {}
        try {
            $ch.Axes(2).TickLabels.Font.Size = 8
            $ch.Axes(2).TickLabels.Font.Name = '宋体'
            $ch.Axes(2).HasMajorGridlines = $true
            $ch.Axes(2).MajorGridlines.Format.Line.ForeColor.RGB = 15132390   # #E6E6E6，浅灰网格，别压住曲线
            $ch.Axes(2).MajorGridlines.Format.Line.Weight = 0.75
        } catch {}
        # Y 轴上下限按实测水温算，留半度余量、分 5 格；上下限固定后最上面的刻度不会被图边切掉
        $lo = 1e9; $hi = -1e9
        foreach ($r in $rows) {
            foreach ($f in @('T进口水温', 'T出口水温')) {
                $v = $r.PSObject.Properties[$f].Value
                if ($null -eq $v -or "$v" -eq '' -or [double]$v -eq 0) { continue }
                if ([double]$v -lt $lo) { $lo = [double]$v }
                if ([double]$v -gt $hi) { $hi = [double]$v }
            }
        }
        if ($lo -gt $hi) { $lo = 22; $hi = 26 }
        # 上下限取整（整数刻度才好看），各留 1 度：最上面的刻度落在图框内，不会被上边切掉
        $axLo = [Math]::Floor($lo) - 1
        $axHi = [Math]::Ceiling($hi) + 1
        $axUnit = if (($axHi - $axLo) -le 8) { 1 } else { 2 }
        try {
            $ch.Axes(2).MinimumScale = $axLo
            $ch.Axes(2).MaximumScale = $axHi
            $ch.Axes(2).MajorUnit = $axUnit
        } catch {}
        try { $ch.HasLegend = $true; $ch.Legend.Position = -4152 } catch {}   # -4152 = 右侧（-4131 是左侧，会压住 Y 轴刻度）
        try { $ch.Legend.Font.Size = 9 } catch {}
        $outDir = Split-Path -Parent $Out
        if ($outDir -and -not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
        if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Force }
        $wb.SaveAs($Out, 51)
        $wb.Close($false)
        $wb = $null
        Write-Output "heat report written: $Out  rows=$n  mode=heatreport"
    }
    finally {
        if ($wb) { try { $wb.Close($false) } catch {} }
        $xl.Quit()
        [System.Runtime.InteropServices.Marshal]::ReleaseComObject($xl) | Out-Null
        [GC]::Collect()
    }
    exit 0
}

if (-not $Template) { $Template = Join-Path $PSScriptRoot '..\..\..\Assets\Legacy\检测报告.xlsx' }
if (-not (Test-Path -LiteralPath $Template)) { throw "template not found: $Template" }

# 只要点过开始，任何停止都要留下 Excel；若开始后立刻异常停止、还没采到行，
# 用模板生成一份“无采集数据”的报告，避免脚本报错不出文件。
if ($n -lt 1) {
    $xl = New-Object -ComObject Excel.Application
    $xl.Visible = $false
    $xl.DisplayAlerts = $false
    $wb = $null
    try {
        $wb = $xl.Workbooks.Open($Template)
        try { $ws = $wb.Worksheets.Item('原始数据') } catch { $ws = $wb.Worksheets.Item($wb.Worksheets.Count) }
        $ws.Cells.Item(2, 1).Value2 = '无采集数据（试验开始后即停止，未形成有效数据行）'
        $outDir = Split-Path -Parent $Out
        if ($outDir -and -not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
        if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Force }
        $wb.SaveAs($Out, 51)
        $wb.Close($false)
        $wb = $null
        Write-Output "report written: $Out  rows=0  empty-run"
    }
    finally {
        if ($wb) { try { $wb.Close($false) } catch {} }
        $xl.Quit()
        [System.Runtime.InteropServices.Marshal]::ReleaseComObject($xl) | Out-Null
        [GC]::Collect()
    }
    exit 0
}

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

# 旧 Form1B 十项由 WPF 内存直接传入，不依赖 IniSetting.ini，也不回写配置文件。
# 传了就以传入值为准（空串也算“现场没填”，单元格就留空），不再回落 ini 的旧值。
if ($BasicInfoJson) {
    $basic = $BasicInfoJson | ConvertFrom-Json
    foreach ($p in $basic.PSObject.Properties) {
        $ini[$p.Name] = "$($p.Value)".Trim()
    }
}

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
$avgMode = if ($hasStage -and ($null -ne (StageAvg $rows 'T1' 3))) { "per-stage (3/5/7/11, skip first 120 ticks)" } else { "20% window (no stage column)" }

$cells = @{}
# 旧 Form1D.Button1_Click 的原始对位（Form1D.cs:1915~1925），SCANSHUC1~10 连排：
# B2←1 样品名称 / G2←2 检测依据 / B3←3 规格型号 / G3←4 环境温度 / I3←5 环境湿度
$cells['B2']  = IniOr 'SCANSHUC1'  ''    # 样品名称
$cells['G2']  = IniOr 'SCANSHUC2'  ''    # 检测依据
# 燃烧时长（分钟）：WPF 版 CSV 的 Time 是“时:分:秒”，时长要取末尾的 Sec 列；
# 旧 rpt CSV 的 Time 本身就是分钟数，没有 Sec 列时按旧口径走。
$hasSec = ($n -gt 0) -and ($rows[0].PSObject.Properties.Name -contains 'Sec')
if ($hasSec) {
    $cells['I2'] = [string][Math]::Floor(([double]$rows[$n - 1].'Sec') / 60.0)
}
else {
    $cells['I2'] = [string][Math]::Floor(([double]$rows[$n - 1].'Time') / 60.0)
}
$cells['B3']  = IniOr 'SCANSHUC3'  ''    # 规格型号
$cells['G3']  = IniOr 'SCANSHUC4'  ''    # 环境温度/℃
$cells['I3']  = IniOr 'SCANSHUC5'  ''    # 环境湿度/%RH
$cells['B4']  = IniOr 'SCANSHUC6'  ''    # 设备编号
$cells['G4']  = IniOr 'SCANSHUC7'  ''    # 燃油类型
# 防火时间：ini/参数里只有 SCANSHUC40（秒），报告这格要的是 min，这里除以 60，保留一位小数。
$fireSec = IniOr 'SCANSHUC40' '300'
$cells['I4']  = [string][Math]::Round(([double]$fireSec / 60.0), 1)
$cells['B5']  = IniOr 'SCANSHUC8'  ''    # 报告编号
$cells['G5']  = IniOr 'SCANSHUC9'  ''    # 检测日期
# 试验边界条件九项：只认 WPF 界面手填值，不再回落 IniSetting.ini。
# 手填没有值的那几项由 WPF 先用 PLC 50 字块补，补不到就传空串，这里就把单元格写空。
$ti = @{}
if ($TestInfoJson) {
    $tip = $TestInfoJson | ConvertFrom-Json
    foreach ($p in $tip.PSObject.Properties) { $ti[$p.Name] = "$($p.Value)".Trim() }
}
function TiOr([string]$key) { if ($ti.ContainsKey($key)) { return $ti[$key] } return '' }

$cells['B7']  = '水平'
$cells['G7']  = TiOr 'SCANSHUC21'   # 气流速度 m/s
$cells['B8']  = TiOr 'SCANSHUC23'   # 振动频率 Hz
$cells['E8']  = TiOr 'SCANSHUC24'   # 振幅 mm
$cells['G8']  = TiOr 'SCANSHUC25'   # 加速度 g
$cells['B9']  = TiOr 'SCANSHUC22'   # 管道内径 mm
$cells['E9']  = TiOr 'SCANSHUC26'   # 流体压力 kPa
$cells['G9']  = TiOr 'SCANSHUC27'   # 流体流量 L/min（旧 Button1_Click: G9 ← SCANSHUC27）
$cells['I9']  = TiOr 'SCANSHUC28'   # 流体温度 ℃（旧 Button1_Click: I9 ← SCANSHUC28）
$cells['B10'] = TiOr 'SCANSHUC29'   # 水流速率 L/min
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

# WPF 侧冻结的 7 个热电偶平均值 + AVG 优先：报告和界面必须是同一组数。
# 传了就直接覆盖，不再从行数据重算（行是每秒平均，界面按帧累加，两者会差一点点）。
if ($AvgJson) {
    $avg = $AvgJson | ConvertFrom-Json
    for ($i = 0; $i -lt 7; $i++) {
        $k = "T$(($i + 1))"
        $p = $avg.PSObject.Properties[$k]
        if ($null -ne $p) { $cells[$pre[$i]] = '{0:F1}' -f ([double]$p.Value) }
    }
    $pa = $avg.PSObject.Properties['AVG']
    if ($null -ne $pa) { $cells['F15'] = '{0:F1}' -f ([double]$pa.Value) }
}

# 校准页只有热电偶段一段，模板里的“后段”那一组（B19..F20 / 热流速率）留空不动。
if ($Mode -ne 'cal') {
    $cells['D16'] = '{0:F1}' -f ($coef * ($postOut - $postIn))
    $cells['G16'] = 0

    $post = @('B19', 'D19', 'E19', 'F19', 'G19', 'H19', 'I19')
    for ($i = 0; $i -lt 7; $i++) {
        $cells[$post[$i]] = '{0:F1}' -f (PostAvg "T$($i + 1)")
    }
    $pw2 = @()
    for ($i = 1; $i -lt 6; $i++) { $pw2 += [double]$cells[$post[$i]] }
    $cells['F20'] = '{0:F1}' -f (($pw2 | Measure-Object -Average).Average)
}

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

    # 图表数据源在模板里写死到第 1800 行。实际数据只有 n 行时，曲线会被压在最左边，
    # X 轴还铺满 1800 个空类别。把数据区之外的整行删掉，图表引用会跟着收缩到 $2:$($n+1)。
    # 模板实际末行不是 1800（实测 1809），必须按模板当前末行删干净，否则尾部残留
    # 一串只有秒数的空行。
    $tplLastRow = $wsData.Cells.Item($wsData.Rows.Count, 2).End(-4162).Row   # -4162 = xlUp
    if ($tplLastRow -gt $n + 1) {
        $wsData.Rows.Item("$($n + 2):$tplLastRow").Delete() | Out-Null
    }
    foreach ($co in $wsRpt.ChartObjects()) {
        $ch = $co.Chart
        foreach ($s in $ch.SeriesCollection()) {
            $f = "$($s.Formula)"
            if ($f -match '1800') {
                $s.Formula = $f.Replace('1800', "$($n + 1)")
            }
        }
        try { $ch.Axes(1).MinimumScaleIsAuto = $true; $ch.Axes(1).MaximumScaleIsAuto = $true } catch {}
        # 温度图有 7 条曲线，图例放顶部/底都会压住曲线，改到右侧竖排
        if ($ch.SeriesCollection().Count -ge 6) {
            try { $ch.Legend.Position = -4152 } catch {}   # -4152 = xlLegendPositionRight
        }
    }

    if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Force }
    $outDir = Split-Path -Parent $Out
    if ($outDir -and -not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
    $wb.SaveAs($Out, 51)     # 51 = xlOpenXMLWorkbook (.xlsx)
    $wb.Close($false)
    $wb = $null
    Write-Output "report written: $Out  rows=$n  mode=$Mode  $avgMode"
}
finally {
    if ($wb) { try { $wb.Close($false) } catch {} }
    $xl.Quit()
    [System.Runtime.InteropServices.Marshal]::ReleaseComObject($xl) | Out-Null
    [GC]::Collect()
}
