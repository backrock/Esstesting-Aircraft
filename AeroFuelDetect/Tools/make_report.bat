@echo off
rem ===========================================================================
rem  make report from a data CSV  (pure ASCII on purpose: no mojibake in notepad)
rem
rem  usage:  make_report.bat  data.csv  [out.xlsx]  [mode]
rem
rem    mode:  sample      sample test report (default, uses report template)
rem           cal         thermocouple calibration report (template, only TC part)
rem           heatreport  heat flux calibration report (report page + raw data page)
rem           thermo / heat / data   single sheet table only
rem
rem  you can also drop a csv file onto this bat (same as passing only arg 1).
rem ===========================================================================
setlocal
set "HERE=%~dp0"
set "PS=%HERE%..\bin\Ui\config\make_report.ps1"

if "%~1"=="" goto usage
if not exist "%~1" goto nocsv
set "CSV=%~1"
set "MODE=%~3"
if "%MODE%"=="" set "MODE=sample"
set "OUT=%~2"
if "%OUT%"=="" set "OUT=%~dpn1_report.xlsx"

if not exist "%PS%" goto nops

echo data : %CSV%
echo mode : %MODE%
echo out  : %OUT%
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%PS%" -Csv "%CSV%" -Out "%OUT%" -Mode "%MODE%"
if errorlevel 1 goto failed
echo.
echo done : %OUT%
if /i not "%NOPAUSE%"=="1" pause
exit /b 0

:usage
echo usage: %~nx0  data.csv  [out.xlsx]  [mode]
echo   mode: sample (default) / cal / heatreport / thermo / heat / data
exit /b 1

:nocsv
echo data file not found: %~1
exit /b 1

:nops
echo report script not found: %PS%
exit /b 1

:failed
echo report FAILED, see the messages above.
if /i not "%NOPAUSE%"=="1" pause
exit /b 1
