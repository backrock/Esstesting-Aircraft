param(
    [switch]$Clean,
    [ValidateSet('x64','x86')][string]$Arch = 'x64'
)

# Builds CommonLib.dll + CppService.exe with the MSVC toolchain that ships with
# Visual Studio, without requiring CMake to be installed.
# Output: CppService\bin\  (config\ is copied next to the binaries)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out  = if ($Arch -eq 'x86') { Join-Path $root 'bin\x86' } else { Join-Path $root 'bin' }
$obj  = Join-Path $root "obj\$Arch"

if ($Clean) {
    Remove-Item -Recurse -Force $out, $obj -ErrorAction SilentlyContinue
}
New-Item -ItemType Directory -Force -Path $out, $obj | Out-Null

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found - is Visual Studio installed?" }
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { throw "No MSVC x64 toolset found." }
$vcvarsName = if ($Arch -eq 'x86') { 'vcvars32.bat' } else { 'vcvars64.bat' }
$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\$vcvarsName"
if (-not (Test-Path $vcvars)) { throw "$vcvarsName not found: $vcvars" }

# Import the MSVC environment into this PowerShell session.
$cmdExe = $env:ComSpec
if (-not $cmdExe -or -not (Test-Path $cmdExe)) { $cmdExe = 'C:\Windows\System32\cmd.exe' }
$envDump = & $cmdExe /c "call `"$vcvars`" >nul 2>&1 && set"
foreach ($line in $envDump) {
    if ($line -match '^([^=]+)=(.*)$') {
        Set-Item -Path "env:$($matches[1])" -Value $matches[2]
    }
}

$defs = '/DUNICODE', '/D_UNICODE', '/DWIN32_LEAN_AND_MEAN', '/DNOMINMAX', '/D_CRT_SECURE_NO_WARNINGS'
$flags = '/nologo', '/std:c++17', '/EHsc', '/W3', '/utf-8', '/MD', '/O2'
$inc = "/I$root\src"

# vcvars64.bat on this machine does not resolve the Windows 10 SDK (WindowsSDKVersion
# stays empty), so the SDK include/lib folders are appended explicitly.
$kitRoot = 'C:\Program Files (x86)\Windows Kits\10'
$sdkVer = Get-ChildItem "$kitRoot\Include" -Directory | Sort-Object Name -Descending |
          Select-Object -First 1 -ExpandProperty Name
if ($sdkVer -and (Test-Path "$kitRoot\Lib\$sdkVer\um\$Arch")) {
    $sdkInc = "$kitRoot\Include\$sdkVer"
    $sdkLib = "$kitRoot\Lib\$sdkVer"
    $env:INCLUDE = @($env:INCLUDE, "$sdkInc\ucrt", "$sdkInc\um", "$sdkInc\shared", "$sdkInc\winrt", "$sdkInc\cppwinrt") -join ';'
    $env:LIB = @($env:LIB, "$sdkLib\ucrt\$Arch", "$sdkLib\um\$Arch") -join ';'
    Write-Host "Windows SDK $sdkVer ($Arch) added to INCLUDE/LIB"
} else {
    throw "Windows 10 SDK ($Arch) not found under $kitRoot"
}

$engineSrc = @(
    'src\core\core_engine.cpp',
    'src\core\core_api.cpp',
    'src\business\action_map.cpp',
    'src\business\command_router.cpp',
    'src\business\detect_flow.cpp',
    'src\device\fuel_device.cpp',
    'src\device\modbus_hub.cpp',
    'src\platform\serial_port.cpp',
    'src\platform\modbus_tcp.cpp',
    'src\platform\modbus_mock.cpp',
    'src\protocol\hostlink.cpp',
    'src\protocol\modbus_rtu.cpp',
    'src\storage\csv_writer.cpp',
    'src\util\fileio.cpp',
    'src\util\inifile.cpp',
    'src\util\json_min.cpp',
    'src\util\logger.cpp'
) | ForEach-Object { Join-Path $root $_ }

# The headless EXE carries its own copy of the engine (no import-lib plumbing);
# the DLL is the one WPF loads and calls in-process.
$serviceSrc = @(
    (Join-Path $root 'src\main.cpp'),
    (Join-Path $root 'src\selftest.cpp')
) + $engineSrc

Write-Host "== compiling CommonLib.dll (engine, called directly by WPF) ==" -ForegroundColor Cyan
Push-Location $obj
& cl @flags @defs $inc /LD $engineSrc `
      /link /OUT:"$out\CommonLib.dll" /IMPLIB:"$obj\CommonLib.lib" /DLL
$dllRc = $LASTEXITCODE

Write-Host "== compiling CppService.exe (headless harness) ==" -ForegroundColor Cyan
& cl @flags @defs $inc $serviceSrc /link /OUT:"$out\CppService.exe" /SUBSYSTEM:CONSOLE
$exeRc = $LASTEXITCODE
Pop-Location

# Compiler intermediates are not needed next to the sources.
Get-ChildItem $obj -Filter *.obj | Remove-Item -Force -ErrorAction SilentlyContinue

if ($exeRc -eq 0) {
    New-Item -ItemType Directory -Force -Path (Join-Path $out 'config') | Out-Null
    Copy-Item (Join-Path $root 'config\service.json') (Join-Path $out 'config\service.json') -Force
    if (Test-Path (Join-Path $root 'config\IniSetting.ini')) {
        Copy-Item (Join-Path $root 'config\IniSetting.ini') (Join-Path $out 'config\IniSetting.ini') -Force
    }
}

if ($dllRc -ne 0 -or $exeRc -ne 0) { throw "Build failed (dll=$dllRc exe=$exeRc)" }
Write-Host "Build OK -> $out" -ForegroundColor Green
Get-ChildItem $out | Select-Object Name, Length

