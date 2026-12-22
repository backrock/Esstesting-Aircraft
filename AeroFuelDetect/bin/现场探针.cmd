@echo off
setlocal
cd /d "%~dp0"
if not exist logs mkdir logs
set STAMP=%date:~0,4%%date:~5,2%%date:~8,2%_%time:~0,2%%time:~3,2%%time:~6,2%
set STAMP=%STAMP: =0%
set OUT=logs\onsite_%STAMP%.txt
echo ==== AeroFuelDetect on-site probe %STAMP% ====
echo log file: %OUT%
echo ============================================== > "%OUT%"
echo ==== AeroFuelDetect on-site probe %STAMP% ==== >> "%OUT%"
echo ============================================== >> "%OUT%"

echo [1/7] COM ports >> "%OUT%"
CppService.exe --ports >> "%OUT%" 2>&1

echo [2/7] PLC HostLink read DM0000 50 words (read only) >> "%OUT%"
CppService.exe --plc-dm-read 0000 50 >> "%OUT%" 2>&1

echo [3/7] PLC HostLink read DM0100 8 words (read only) >> "%OUT%"
CppService.exe --plc-dm-read 0100 8 --timeout 800 >> "%OUT%" 2>&1

echo [4/7] Modbus RTU COM1 slaves 1-16 (read only) >> "%OUT%"
CppService.exe --rtu-probe --port COM1 --slaves 1-16 >> "%OUT%" 2>&1

echo [5/7] Modbus RTU COM3 slaves 1-8 (read only) >> "%OUT%"
CppService.exe --rtu-probe --port COM3 --slaves 1-8 >> "%OUT%" 2>&1

echo [6/7] Modbus TCP modules, raw registers + eng values >> "%OUT%"
CppService.exe --modbus-probe >> "%OUT%" 2>&1

echo [7/7] one snapshot (pressure/flow engineering values) >> "%OUT%"
CppService.exe --snapshot >> "%OUT%" 2>&1

echo ============================================== >> "%OUT%"
echo done. >> "%OUT%"

type "%OUT%"
echo.
echo ---------- finished ----------
echo Send back the whole "logs" folder, plus this file:
echo   %OUT%
pause
