param(
    [Parameter(Mandatory = $true)][string]$Csv,
    [Parameter(Mandatory = $true)][string]$Out,
    [Parameter(Mandatory = $true)][string]$Template,
    [string]$SampleNo = "",
    [int]$Seconds = 0
)

$ErrorActionPreference = 'Stop'
$xl = $null
$book = $null
$sheet1 = $null
$sheet2 = $null
try {
    if (-not (Test-Path -LiteralPath $Csv -PathType Leaf)) { throw "missing csv: $Csv" }
    if (-not (Test-Path -LiteralPath $Template -PathType Leaf)) { throw "missing template: $Template" }

    # Import-Csv respects quoted commas and escaped quotes in alarm text.
    $rows = @(Import-Csv -LiteralPath $Csv -Encoding UTF8)
    if ($rows.Count -eq 0) { throw "csv has no data rows: $Csv" }
    $headers = @($rows[0].PSObject.Properties.Name)
    if ($headers.Count -eq 0) { throw "csv has no columns" }
    $rowCount = $rows.Count
    $colCount = $headers.Count
    $data = New-Object 'object[,]' $rowCount, $colCount
    for ($i = 0; $i -lt $rowCount; $i++) {
        for ($j = 0; $j -lt $colCount; $j++) {
            $value = $rows[$i].PSObject.Properties[$headers[$j]].Value
            $data[$i, $j] = if ($null -eq $value) { "" } else { [string]$value }
        }
    }

    $xl = New-Object -ComObject Excel.Application
    $xl.Visible = $false
    $xl.DisplayAlerts = $false
    $book = $xl.Workbooks.Open($Template)
    $sheet2 = $book.Sheets.Item(2)
    $sheet2.Range("A2").Resize($rowCount, $colCount).Value2 = $data
    $sheet1 = $book.Sheets.Item(1)
    if ($SampleNo -ne "") { $sheet1.Range("D2").Value2 = $SampleNo }
    $sheet1.Range("D3").Value2 = (Get-Date).ToString("yyyy/MM/dd")
    if ($Seconds -gt 0) { $sheet1.Range("D4").Value2 = $Seconds }

    $outDir = Split-Path -Parent $Out
    if ($outDir -and -not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
    $book.SaveAs($Out, 51)
    Write-Output "saved: $Out rows=$rowCount cols=$colCount"
}
catch {
    [Console]::Error.WriteLine("report generation failed: " + $_.Exception.Message)
    exit 1
}
finally {
    if ($book) { try { $book.Close($false) } catch { } }
    if ($xl) {
        try { $xl.Quit() } catch { }
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($xl)
    }
    if ($sheet1) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($sheet1) }
    if ($sheet2) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($sheet2) }
    [GC]::Collect()
    [GC]::WaitForPendingFinalizers()
}
