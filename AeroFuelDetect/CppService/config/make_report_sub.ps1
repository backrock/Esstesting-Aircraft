param(
    [Parameter(Mandatory = $true)][string]$Csv,
    [Parameter(Mandatory = $true)][string]$Out,
    [Parameter(Mandatory = $true)][string]$Template,
    [string]$SampleNo = "",
    [int]$Seconds = 0
)

# Fills one of the old sub-report templates (RYTestReport1..4.xlsx) from the CSV
# produced by one automated flow run.
#
#   Sheets(2) = 原始数据 : the data block is pasted at A2 (header row dropped,
#                          same as the old CSVTo2DArray which started at line 1)
#   Sheets(1) = 报告     : D2 = 样品编号, D3 = 日期, D4 = 测试秒数 (8E only)
#
# The old forms wrote exactly these cells (Form8B:1248-1249, Form8C:805-806,
# Form8D:804-805, Form8E:988-990). Nothing is written back to the template.

$ErrorActionPreference = 'Stop'
trap {
    Write-Output ("FAILED at line " + $_.InvocationInfo.ScriptLineNumber + " : " + $_.Exception.Message)
    exit 1
}

if (-not (Test-Path -LiteralPath $Csv)) { Write-Output "missing csv: $Csv"; exit 2 }
if (-not (Test-Path -LiteralPath $Template)) { Write-Output "missing template: $Template"; exit 2 }

$lines = [System.IO.File]::ReadAllLines($Csv, [System.Text.Encoding]::UTF8) |
         Where-Object { $_.Trim() -ne '' }
if ($lines.Count -le 1) { Write-Output "csv has no data rows: $Csv"; exit 3 }

# 第一行是表头，不贴（旧工程 CSVTo2DArray 也是从第 1 行开始取）
$dataLines = $lines[1..($lines.Count - 1)]
$rowCount = $dataLines.Count
$cols = ($dataLines[0] -split ',').Count
if ($rowCount -le 0 -or $cols -le 0) { Write-Output "csv shape invalid"; exit 3 }

$arr = New-Object 'object[,]' $rowCount, $cols
for ($i = 0; $i -lt $rowCount; $i++) {
    $parts = $dataLines[$i] -split ','
    for ($j = 0; $j -lt $cols; $j++) {
        $arr[$i, $j] = if ($j -lt $parts.Count) { $parts[$j].Trim() } else { "" }
    }
}

$xl = $null
$book = $null
try {
    $xl = New-Object -ComObject Excel.Application
    $xl.Visible = $false
    $xl.DisplayAlerts = $false
    $book = $xl.Workbooks.Open($Template)

    $s2 = $book.Sheets.Item(2)
    $s2.Range("A2").Resize($rowCount, $cols).Value2 = $arr

    $s1 = $book.Sheets.Item(1)
    if ($SampleNo -ne "") { $s1.Range("D2").Value2 = $SampleNo }
    $s1.Range("D3").Value2 = (Get-Date).ToString("yyyy/MM/dd")
    if ($Seconds -gt 0) { $s1.Range("D4").Value2 = $Seconds }

    # 51 = xlOpenXMLWorkbook (.xlsx)
    $book.SaveAs($Out, 51)
    Write-Output ("saved: " + $Out + "  rows=" + $rowCount + "  cols=" + $cols)
}
finally {
    if ($book) { $book.Close($false) }
    if ($xl) { $xl.Quit() }
    [System.Runtime.InteropServices.Marshal]::ReleaseComObject($xl) | Out-Null
    [GC]::Collect()
    [GC]::WaitForPendingFinalizers()
}
exit 0
