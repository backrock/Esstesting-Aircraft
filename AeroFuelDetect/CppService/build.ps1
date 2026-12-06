param(
    [switch]$Clean
)

# Builds the x64 Debug engine and diagnostic executable with Visual Studio's MSVC.
# Output: AeroFuelDetect\bin\  (runtime configuration is copied to config\)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$appRoot = Split-Path -Parent $root
$out = Join-Path $appRoot 'bin'
$obj = Join-Path $root 'obj\x64\Debug'

if ($Clean) {
    foreach ($name in @(
        'CommonLib.dll', 'CommonLib.pdb', 'CommonLib.lib', 'CommonLib.exp', 'CommonLib.ilk',
        'CppService.exe', 'CppService.pdb', 'CppService.ilk', 'CppService.lib', 'CppService.exp'
    )) {
        Remove-Item -LiteralPath (Join-Path $out $name) -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $obj) {
        Remove-Item -LiteralPath $obj -Recurse -Force
    }
}
New-Item -ItemType Directory -Force -Path $out, $obj | Out-Null

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found - is Visual Studio installed?" }
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { throw "No MSVC x64 toolset found." }
$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path $vcvars)) { throw "vcvars64.bat not found: $vcvars" }

# Import the MSVC environment into this PowerShell session.
$cmdExe = $env:ComSpec
if (-not $cmdExe -or -not (Test-Path $cmdExe)) { $cmdExe = 'C:\Windows\System32\cmd.exe' }
$envDump = & $cmdExe /c "call `"$vcvars`" >nul 2>&1 && set"
foreach ($line in $envDump) {
    if ($line -match '^([^=]+)=(.*)$') {
        Set-Item -Path "env:$($matches[1])" -Value $matches[2]
    }
}

$defs = '/DUNICODE', '/D_UNICODE', '/DWIN32_LEAN_AND_MEAN', '/DNOMINMAX', '/D_CRT_SECURE_NO_WARNINGS', '/D_DEBUG'
$flags = '/nologo', '/std:c++17', '/EHsc', '/W3', '/utf-8', '/MDd', '/Od', '/Zi'
$inc = "/I$root\src"

# vcvars64.bat on this machine does not resolve the Windows 10 SDK (WindowsSDKVersion
# stays empty), so the x64 SDK include/lib folders are appended explicitly.
$kitRoot = 'C:\Program Files (x86)\Windows Kits\10'
$sdkVer = Get-ChildItem "$kitRoot\Include" -Directory | Sort-Object Name -Descending |
          Select-Object -First 1 -ExpandProperty Name
if ($sdkVer -and (Test-Path "$kitRoot\Lib\$sdkVer\um\x64")) {
    $sdkInc = "$kitRoot\Include\$sdkVer"
    $sdkLib = "$kitRoot\Lib\$sdkVer"
    $env:INCLUDE = @($env:INCLUDE, "$sdkInc\ucrt", "$sdkInc\um", "$sdkInc\shared", "$sdkInc\winrt", "$sdkInc\cppwinrt") -join ';'
    $env:LIB = @($env:LIB, "$sdkLib\ucrt\x64", "$sdkLib\um\x64") -join ';'
    Write-Host "Windows SDK $sdkVer (x64) added to INCLUDE/LIB"
} else {
    throw "Windows 10 SDK (x64) not found under $kitRoot"
}

# Scan src\ recursively so newly added .cpp files are picked up automatically
# (a hand-maintained list silently dropped report/auto/device_bus and broke the link).
# src\tools\*.cpp 只属于命令行测试入口（EXE），不进 WPF 加载的 DLL。
$allSrc = @(Get-ChildItem -LiteralPath (Join-Path $root 'src') -Recurse -Filter *.cpp -File |
    Sort-Object FullName |
    ForEach-Object { $_.FullName } |
    Where-Object { $_ -notmatch '\\(main|selftest)\.cpp$' })

$toolSrc = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\tools') -Recurse -Filter *.cpp -File |
    Sort-Object FullName |
    ForEach-Object { $_.FullName })

# src\tools\*.cpp 只属于命令行测试入口（EXE），不进 WPF 加载的 DLL。
$engineSrc = @($allSrc | Where-Object { $_ -notmatch '\\src\\tools\\' })

# The headless EXE carries its own copy of the engine (no import-lib plumbing);
# the DLL is the one WPF loads and calls in-process.
$serviceSrc = @(
    (Join-Path $root 'src\main.cpp'),
    (Join-Path $root 'src\selftest.cpp')
) + $toolSrc + $engineSrc

Write-Host "== compiling CommonLib.dll (engine, called directly by WPF) ==" -ForegroundColor Cyan
Push-Location $obj
& cl @flags @defs $inc /LD $engineSrc `
      /link /DEBUG /OUT:"$out\CommonLib.dll" /PDB:"$out\CommonLib.pdb" /IMPLIB:"$obj\CommonLib.lib" /DLL
$dllRc = $LASTEXITCODE

Write-Host "== compiling CppService.exe (headless harness) ==" -ForegroundColor Cyan
& cl @flags @defs $inc $serviceSrc `
      /link /DEBUG /OUT:"$out\CppService.exe" /PDB:"$out\CppService.pdb" /SUBSYSTEM:CONSOLE
$exeRc = $LASTEXITCODE
Pop-Location

# Compiler intermediates are not needed next to the sources.
Get-ChildItem $obj -Filter *.obj | Remove-Item -Force -ErrorAction SilentlyContinue

if ($exeRc -eq 0) {
    # 2026-12-06：运行期配置按所有者分四个目录，构建只检查、不生成、不覆盖：
    #   Engine\config  Serial\config  Modbus\config  Ui\config
    $required = @(
        'Engine\config\core.json', 'Engine\config\auto_flows.json', 'Engine\config\IniSetting.ini',
        'Serial\config\serial.json',
        'Modbus\config\modbus.json', 'Modbus\config\acq_params.json',
        'Ui\config\make_report.ps1', 'Ui\config\make_report_sub.ps1'
    )
    $missing = @()
    foreach ($name in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $out $name))) { $missing += $name }
    }
    if ($missing.Count -gt 0) {
        Write-Host "WARNING: bin is missing: $($missing -join ', ')" -ForegroundColor Yellow
        Write-Host "         (运行期配置只放在 bin\Engine|Serial|Modbus|Ui\config 下，构建不会生成它们)" -ForegroundColor Yellow
    }
    foreach ($name in @('Engine\data', 'Engine\logs', 'Serial\logs', 'Modbus\data', 'Modbus\logs', 'Ui\logs')) {
        New-Item -ItemType Directory -Force -Path (Join-Path $out $name) | Out-Null
    }

    $crtRoot = Join-Path $vsPath 'VC\Redist\MSVC'
    $crt = Get-ChildItem -LiteralPath $crtRoot -Recurse -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match 'debug_nonredist\\x64\\Microsoft\.VC\d+\.DebugCRT$' } |
        Select-Object -First 1
    if (-not $crt) { throw "x64 Debug CRT not found under $crtRoot" }
    $ucrt = Join-Path $kitRoot "bin\$sdkVer\x64\ucrt\ucrtbased.dll"
    if (-not (Test-Path -LiteralPath $ucrt)) { throw "UCRT debug runtime not found: $ucrt" }
    foreach ($name in @('msvcp140d.dll', 'vcruntime140d.dll', 'vcruntime140_1d.dll')) {
        $source = Join-Path $crt.FullName $name
        if (-not (Test-Path -LiteralPath $source)) { throw "Debug CRT dependency missing: $source" }
        Copy-Item -LiteralPath $source -Destination $out -Force
    }
    Copy-Item -LiteralPath $ucrt -Destination $out -Force
}

if ($dllRc -ne 0 -or $exeRc -ne 0) { throw "Build failed (dll=$dllRc exe=$exeRc)" }

# Keep the final Debug PDBs, but discard linker-only and compiler intermediates.
foreach ($name in @(
    'CommonLib.lib', 'CommonLib.exp', 'CommonLib.ilk',
    'CppService.lib', 'CppService.exp', 'CppService.ilk'
)) {
    Remove-Item -LiteralPath (Join-Path $out $name) -Force -ErrorAction SilentlyContinue
}
if (Test-Path -LiteralPath $obj) {
    Remove-Item -LiteralPath $obj -Recurse -Force
}
foreach ($directory in @((Join-Path $root 'obj\x64'), (Join-Path $root 'obj'))) {
    if ((Test-Path -LiteralPath $directory) -and
        -not (Get-ChildItem -LiteralPath $directory -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $directory -Force
    }
}

Write-Host "Build OK -> $out" -ForegroundColor Green
Get-ChildItem $out -File | Where-Object { $_.Name -match '^(CommonLib|CppService)\.' } | Select-Object Name, Length

