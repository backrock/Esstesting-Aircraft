# One-click build for AeroFuelDetect: C++ engine (CommonLib.dll + CppService.exe)
# and the WPF client. Run from anywhere:
#   powershell -ExecutionPolicy Bypass -File D:\...\AeroFuelDetect\build_all.ps1
# Optional: -Clean to wipe bin\ and obj\ first.
param(
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$cpp  = Join-Path $root 'CppService'
$wpf  = Join-Path $root 'WpfUiClient'

# ---- 1. C++ engine -----------------------------------------------------------
Write-Host "== [1/2] building C++ engine ==" -ForegroundColor Cyan
$cppLog = Join-Path $cpp 'build_out.txt'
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
& (Join-Path $cpp 'bin\CppService.exe') --selftest
if ($LASTEXITCODE -ne 0) {
    Write-Host "selftest FAILED" -ForegroundColor Red
    exit 1
}

$wpfOut = Join-Path $wpf 'bin\x64\Debug\net10.0-windows'
Write-Host ""
Write-Host "Build OK" -ForegroundColor Green
Write-Host "  DLL : $(Join-Path $cpp 'bin\CommonLib.dll')"
Write-Host "  EXE : $(Join-Path $cpp 'bin\CppService.exe')"
Write-Host "  APP : $(Join-Path $wpfOut 'WpfAppUI.exe')"
Write-Host ""
Write-Host "Run the UI:  $(Join-Path $wpfOut 'WpfAppUI.exe')"
Write-Host "Headless:    $(Join-Path $cpp 'bin\CppService.exe') --snapshot"

