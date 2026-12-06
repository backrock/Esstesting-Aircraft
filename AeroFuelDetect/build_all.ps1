# One-click build for AeroFuelDetect: C++ engine (CommonLib.dll + CppService.exe)
# and the WPF client. Run from anywhere:
#   powershell -ExecutionPolicy Bypass -File D:\...\AeroFuelDetect\build_all.ps1
# Optional: -Clean to rebuild C++ outputs and intermediates. Runtime config/data are preserved.
param(
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$cpp  = Join-Path $root 'CppService'
$wpf  = Join-Path $root 'WpfUiClient'
$out  = Join-Path $root 'bin'

# ---- 1. C++ engine -----------------------------------------------------------
Write-Host "== [1/2] building C++ engine ==" -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $out | Out-Null
$cppLog = Join-Path $cpp 'build_all.log'
if ($Clean) {
    & powershell -NoProfile -File (Join-Path $cpp 'build.ps1') -Clean *> $cppLog
} else {
    & powershell -NoProfile -File (Join-Path $cpp 'build.ps1') *> $cppLog
}
if ($LASTEXITCODE -ne 0) {
    Write-Host "C++ build FAILED, see $cppLog" -ForegroundColor Red
    Select-String -Path $cppLog -Pattern ' error ' | Select-Object -First 15 | ForEach-Object { Write-Host $_.Line }
    exit 1
}

# ---- 2. WPF client -----------------------------------------------------------
Write-Host "== [2/2] building WPF client ==" -ForegroundColor Cyan
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source }
if (-not $dotnet) { throw 'dotnet.exe not found (install the .NET SDK, net10.0 desktop runtime/targeting pack)' }

Push-Location $wpf
try {
    & $dotnet build -c Debug -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { Write-Host "WPF build FAILED" -ForegroundColor Red; exit 1 }
} finally {
    Pop-Location
}

# ---- 3. Quick smoke test of the engine --------------------------------------
Write-Host "== selftest ==" -ForegroundColor Cyan
& (Join-Path $out 'CppService.exe') --selftest
if ($LASTEXITCODE -ne 0) {
    Write-Host "selftest FAILED" -ForegroundColor Red
    exit 1
}

# dotnet's Debug intermediates are confined to this configuration-specific tree;
# NuGet restore metadata uses the exact generated filenames removed below.
$wpfObj = Join-Path $wpf 'obj'
$wpfDebugObj = Join-Path $wpfObj 'x64\Debug'
if (Test-Path -LiteralPath $wpfDebugObj) {
    Remove-Item -LiteralPath $wpfDebugObj -Recurse -Force
}
foreach ($name in @(
    'project.assets.json', 'project.nuget.cache',
    'WpfAppUI.csproj.nuget.dgspec.json',
    'WpfAppUI.csproj.nuget.g.props', 'WpfAppUI.csproj.nuget.g.targets'
)) {
    Remove-Item -LiteralPath (Join-Path $wpfObj $name) -Force -ErrorAction SilentlyContinue
}
Get-ChildItem -LiteralPath $wpfObj -File -Filter 'WpfAppUI_*_wpftmp.csproj.nuget.*' -ErrorAction SilentlyContinue |
    Remove-Item -Force -ErrorAction SilentlyContinue
foreach ($directory in @((Join-Path $wpfObj 'x64'), $wpfObj)) {
    if ((Test-Path -LiteralPath $directory) -and
        -not (Get-ChildItem -LiteralPath $directory -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $directory -Force
    }
}

# Keep required runtime files and Debug symbols in bin; remove obsolete copies
# from the former root-level output location after the new build has passed.
foreach ($name in @(
    'CommonLib.dll', 'CommonLib.pdb', 'CommonLib.lib', 'CommonLib.exp', 'CommonLib.ilk',
    'CppService.exe', 'CppService.pdb', 'CppService.lib', 'CppService.exp', 'CppService.ilk',
    'WpfAppUI.exe', 'WpfAppUI.dll', 'WpfAppUI.pdb', 'WpfAppUI.deps.json',
    'WpfAppUI.runtimeconfig.json', 'WpfAppUI.runtimeconfig.dev.json',
    'msvcp140d.dll', 'vcruntime140d.dll', 'vcruntime140_1d.dll', 'ucrtbased.dll'
)) {
    Remove-Item -LiteralPath (Join-Path $root $name) -Force -ErrorAction SilentlyContinue
}
Remove-Item -LiteralPath $cppLog -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath (Join-Path $cpp 'obj\build_all.log') -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath (Join-Path $out 'WpfAppUI.runtimeconfig.dev.json') -Force -ErrorAction SilentlyContinue
foreach ($directory in @((Join-Path $cpp 'obj\x64'), (Join-Path $cpp 'obj'))) {
    if ((Test-Path -LiteralPath $directory) -and
        -not (Get-ChildItem -LiteralPath $directory -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $directory -Force
    }
}

Write-Host ""
Write-Host "Build OK" -ForegroundColor Green
Write-Host "  DLL : $(Join-Path $out 'CommonLib.dll')"
Write-Host "  EXE : $(Join-Path $out 'CppService.exe')"
Write-Host "  APP : $(Join-Path $out 'WpfAppUI.exe')"
Write-Host ""
Write-Host "Run the UI:  $(Join-Path $out 'WpfAppUI.exe')"
Write-Host "Headless:    $(Join-Path $out 'CppService.exe') --snapshot"

