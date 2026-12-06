# sync_dist.ps1 - 把 WPF 的两个输出目录同步到同一份最新代码：
#   1) AeroFuelDetect\bin\                     框架依赖版，日常开发/现场调试用
#   2) dist\win-x64                                自包含版，拷到工控机免安装直接用
#
# 用法（在任意目录执行）：
#   powershell -ExecutionPolicy Bypass -File D:\...\AeroFuelDetect\sync_dist.ps1
#   加 -SkipBuild 只做复制、不重新编译
#
# 说明：
#   * CommonLib.dll 取自 AeroFuelDetect\bin\（当前是 x64 Debug /MDd 版）。若它依赖
#     MSVCP140D.dll 这类调试运行库，脚本会自动把 4 个 D 版 CRT 拷进两个目录，
#     否则工控机会出现"进程在、界面不出来"。
#   * 只增加/覆盖文件，不删除 dist 里已有的 data\ logs\ 使用说明.txt 等。

param(
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

$root   = $PSScriptRoot
$cppBin = Join-Path $root 'bin'
$wpf    = Join-Path $root 'WpfUiClient'
$binOut = Join-Path $root 'bin'
$dist   = Join-Path $root 'dist\win-x64'
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = (Get-Command dotnet).Source }

function Step($text) { Write-Host ""; Write-Host "== $text ==" -ForegroundColor Cyan }

# ---------------------------------------------------------------- 0. 前置检查
Step '0/6 检查输入'
$commonLib = Join-Path $cppBin 'CommonLib.dll'
if (-not (Test-Path $commonLib)) {
    throw "CommonLib.dll 不存在：$commonLib（先编 C++ 侧）"
}
Write-Host "CommonLib.dll : $((Get-Item $commonLib).Length) 字节  $((Get-Item $commonLib).LastWriteTime)"

# ---------------------------------------------------------------- 1. 编译
if (-not $SkipBuild) {
    Step '1/6 编译 WPF（Debug-x64）'
    Push-Location $wpf
    try {
        & $dotnet build -c Debug -p:Platform=x64 | Select-String -Pattern 'error|warning CS|已成功生成|Build succeeded' | Select-Object -Last 5
        if ($LASTEXITCODE -ne 0) { throw "dotnet build 失败" }
    } finally { Pop-Location }

    Step '2/6 自包含发布（Release win-x64）'
    $pubTmp = Join-Path $env:TEMP 'AeroFuelDetect_publish'
    if (Test-Path $pubTmp) { Remove-Item -LiteralPath $pubTmp -Recurse -Force }
    Push-Location $wpf
    try {
        & $dotnet publish -c Release -r win-x64 --self-contained true -p:Platform=x64 -o $pubTmp |
            Select-String -Pattern 'error|已成功|-> ' | Select-Object -Last 4
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }
    } finally { Pop-Location }
} else {
    Step '1-2/6 跳过编译'
    $pubTmp = $null
}

# ---------------------------------------------------------------- 3. 铺 dist
Step '3/6 铺 dist\win-x64'
if ($pubTmp) {
    Copy-Item -Path "$pubTmp\*" -Destination $dist -Recurse -Force
    Write-Host "已用发布产物覆盖：$dist"
} else {
    Write-Host "跳过（-SkipBuild）"
}

# ---------------------------------------------------------------- 4. CRT 判定
Step '4/6 判断是否需要 D 版 CRT'
$dumpbin = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio' -Recurse -Filter dumpbin.exe -ErrorAction SilentlyContinue |
           Where-Object { $_.FullName -match 'Hostx64\\x64' } | Select-Object -First 1
$needsD = $true
if ($dumpbin) {
    $deps = & $dumpbin.FullName /dependents $commonLib 2>&1 | Out-String
    $needsD = $deps -match 'MSVCP140D\.dll|VCRUNTIME140D\.dll|ucrtbased\.dll'
}
Write-Host ("CommonLib 依赖调试运行库: " + $needsD)

if ($needsD) {
    $crt = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio' -Recurse -Directory -ErrorAction SilentlyContinue |
           Where-Object { $_.FullName -match 'debug_nonredist\\x64\\Microsoft\.VC\d+\.DebugCRT$' } |
           Select-Object -First 1
    $ucrt = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^10\.' } |
            Sort-Object Name -Descending | Select-Object -First 1 |
            ForEach-Object { Join-Path $_.FullName 'x64\ucrt\ucrtbased.dll' }
    if (-not $crt) { throw '找不到 VS 的 DebugCRT 目录' }
    if (-not (Test-Path $ucrt)) { throw "找不到 ucrtbased.dll：$ucrt" }

    foreach ($target in @($binOut, $dist)) {
        Copy-Item -LiteralPath (Join-Path $crt.FullName 'msvcp140d.dll')       -Destination $target -Force
        Copy-Item -LiteralPath (Join-Path $crt.FullName 'vcruntime140d.dll')   -Destination $target -Force
        Copy-Item -LiteralPath (Join-Path $crt.FullName 'vcruntime140_1d.dll') -Destination $target -Force
        Copy-Item -LiteralPath $ucrt                                           -Destination $target -Force
        Write-Host "  CRT -> $target"
    }
} else {
    Write-Host "  不需要，跳过"
}

# ---------------------------------------------------------------- 5. 资产补齐
Step '5/6 补报告模板与探针'
$tpl = Join-Path $root 'Assets\Legacy\检测报告.xlsx'
if (Test-Path $tpl) {
    Copy-Item -LiteralPath $tpl -Destination (Join-Path $dist 'config\检测报告.xlsx') -Force
    Copy-Item -LiteralPath $tpl -Destination $dist -Force
    Copy-Item -LiteralPath $tpl -Destination (Join-Path $binOut 'config') -Force
    Write-Host "  检测报告.xlsx -> dist / dist\config / bin\config"
}
$svc = Join-Path $cppBin 'CppService.exe'
if (Test-Path $svc) {
    Copy-Item -LiteralPath $svc -Destination $dist -Force
    $probe = Join-Path $cppBin '现场探针.cmd'
    if (Test-Path $probe) { Copy-Item -LiteralPath $probe -Destination $dist -Force }
    Write-Host "  CppService.exe (+ optional 现场探针.cmd) -> dist"
}

# ---------------------------------------------------------------- 6. 验收
Step '6/6 验收'
foreach ($d in @($binOut, $dist)) {
    $ui = Join-Path $d 'WpfAppUI.dll'
    $cl = Join-Path $d 'CommonLib.dll'
    if (-not (Test-Path $ui)) { Write-Host "  缺 WpfAppUI.dll：$d" -ForegroundColor Red; continue }
    $hasBtn = ([System.Text.Encoding]::UTF8.GetString([System.IO.File]::ReadAllBytes($ui))).Contains('保存并出报告')
    $uiInfo = Get-Item $ui; $clInfo = Get-Item $cl -ErrorAction SilentlyContinue
    Write-Host ("  " + $d)
    Write-Host ("    WpfAppUI.dll  " + $uiInfo.Length + " 字节  " + $uiInfo.LastWriteTime.ToString('yyyy-MM-dd HH:mm') + "  保存并出报告=" + $hasBtn)
    if ($clInfo) {
        Write-Host ("    CommonLib.dll " + $clInfo.Length + " 字节  " + $clInfo.LastWriteTime.ToString('yyyy-MM-dd HH:mm'))
    }
}

Write-Host ""
Write-Host "同步完成。" -ForegroundColor Green
Write-Host "  开发/调试 : $binOut  (需要目标机装 .NET 10 Desktop Runtime)"
Write-Host "  现场部署 : $dist  (自包含，拷整目录即可)"
