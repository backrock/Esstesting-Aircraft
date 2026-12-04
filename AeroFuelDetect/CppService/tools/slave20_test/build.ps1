# 编译 slave20_test.exe（独立测试工具，只编这一个文件，不碰 CommonLib / CppService）
# 用法： powershell -ExecutionPolicy Bypass -File .\build.ps1
param(
    [ValidateSet('x64','x86')][string]$Arch = 'x64'
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$src  = Join-Path $here 'slave20_test.cpp'
$exe  = Join-Path $here 'slave20_test.exe'
$obj  = Join-Path $here 'obj'

New-Item -ItemType Directory -Force -Path $obj | Out-Null

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found" }
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { throw "No MSVC toolset found." }
$vcvarsName = if ($Arch -eq 'x86') { 'vcvars32.bat' } else { 'vcvars64.bat' }
$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\$vcvarsName"
if (-not (Test-Path $vcvars)) { throw "$vcvarsName not found: $vcvars" }

$cmdExe = $env:ComSpec
if (-not $cmdExe -or -not (Test-Path $cmdExe)) { $cmdExe = 'C:\Windows\System32\cmd.exe' }
$envDump = & $cmdExe /c "call `"$vcvars`" >nul 2>&1 && set"
foreach ($line in $envDump) {
    if ($line -match '^([^=]+)=(.*)$') { Set-Item -Path "env:$($matches[1])" -Value $matches[2] }
}

# 这台机器的 vcvars64 解析不到 Windows 10 SDK，显式补 INCLUDE/LIB（与 CppService\build.ps1 一致）
$kitRoot = 'C:\Program Files (x86)\Windows Kits\10'
$sdkVer = Get-ChildItem "$kitRoot\Include" -Directory | Sort-Object Name -Descending |
          Select-Object -First 1 -ExpandProperty Name
if ($sdkVer -and (Test-Path "$kitRoot\Lib\$sdkVer\um\$Arch")) {
    $sdkInc = "$kitRoot\Include\$sdkVer"
    $sdkLib = "$kitRoot\Lib\$sdkVer"
    $env:INCLUDE = @($env:INCLUDE, "$sdkInc\ucrt", "$sdkInc\um", "$sdkInc\shared", "$sdkInc\winrt", "$sdkInc\cppwinrt") -join ';'
    $env:LIB = @($env:LIB, "$sdkLib\ucrt\$Arch", "$sdkLib\um\$Arch") -join ';'
} else {
    throw "Windows SDK ($Arch) not found under $kitRoot"
}

Push-Location $obj
& cl /nologo /std:c++17 /EHsc /W3 /utf-8 /MD /O2 /D_CRT_SECURE_NO_WARNINGS $src /Fe:"$exe" /link /SUBSYSTEM:CONSOLE
$rc = $LASTEXITCODE
Pop-Location

Get-ChildItem $obj -Filter *.obj | Remove-Item -Force -ErrorAction SilentlyContinue
if ($rc -ne 0) { throw "build failed ($rc)" }
Write-Host "Build OK -> $exe" -ForegroundColor Green
