@echo off
setlocal
for %%F in ("%~dp0*.ps1") do set "SCRIPT=%%~fF"
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
echo.
pause