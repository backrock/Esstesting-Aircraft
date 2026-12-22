@echo off
chcp 65001 > nul
setlocal
cd /d "%~dp0"
if not exist CppService.exe (
  echo CppService.exe not found in %~dp0
  pause
  exit /b 2
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0handshake_test.ps1" %*
set RC=%errorlevel%
echo.
if not "%RC%"=="0" pause
exit /b %RC%