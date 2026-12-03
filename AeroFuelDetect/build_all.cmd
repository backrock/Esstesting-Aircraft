@echo off
rem Double-click build: C++ engine first, then the WPF client.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build_all.ps1" %*
if errorlevel 1 (
  echo.
  echo BUILD FAILED - see AeroFuelDetect\CppService\build_out.txt
  pause
  exit /b 1
)
echo.
pause
