#pragma once
// CommonLib.dll public interface consumed by the WPF client through P/Invoke.
//
// The WPF process loads this DLL and calls it directly - there is no server
// process, no named pipe and no publish/subscribe. The DLL itself owns the serial
// ports, the PLC protocol, the test state machine, CSV and logging.
//
// Threading: every exported function is safe to call from the UI thread; the
// acquisition thread inside the DLL keeps running on its own.
//
// Return codes are one stable set shared with the WPF client; every failure also
// writes {"ok":false,"code":"E_...","message":"..."} into outJson when the buffer
// allows, and always sets Core_LastError(). The numeric values never change.
//   0 CORE_OK             success
//   1 CORE_ERR_RUNTIME    engine not started / start failed
//   2 CORE_ERR_BUFFER     outJson too small
//   3 CORE_ERR_ARG        bad argument (bad JSON, empty id, ...)
//   4 CORE_ERR_IO         file / process / internal failure
//   5 CORE_ERR_DEVICE_BUSY bench already running another flow
//   6 CORE_ERR_TIMEOUT    device or script did not answer in time
//   7 CORE_ERR_OFFLINE    device / port not connected
//   8 CORE_ERR_REJECTED   device refused the request (write disabled, 0x8000, ...)
#ifdef __cplusplus
extern "C" {
#endif

#ifdef COMMONLIB_EXPORTS
#define CORE_API __declspec(dllexport)
#else
#define CORE_API
#endif

// Starts the engine. cfgPath may be "" => <dll dir>\Engine\config\core.json (serial/modbus merged).
CORE_API int         Core_Start(const char* cfgPath);
CORE_API void        Core_Stop(void);
CORE_API int         Core_IsRunning(void);
CORE_API const char* Core_LastError(void);

// Real-time payload of the last acquisition cycle ({"ok":true,"data":{...}}).
CORE_API int Core_GetSnapshot(char* outJson, int outCap);
// Run flags, CSV paths, action catalog, position start address.
CORE_API int Core_GetState(char* outJson, int outCap);
// Global config (simulate / write_enabled / channel config).
CORE_API int Core_GetConfig(char* outJson, int outCap);
// Log ring: {"ok":true,"data":{"cursor":N,"lines":[{"id":..,"text":".."}]}}
CORE_API int Core_GetLogs(long long sinceId, char* outJson, int outCap);
// Raw IniSetting.ini contents: {\"ok\":true,\"data\":{\"count\":N,\"values\":{...}}}
CORE_API int Core_GetIni(char* outJson, int outCap);
// Automatically discovered chart series ("history") or generated demo ("sim").
CORE_API int Core_GetTrend(const char* source, char* outJson, int outCap);
// Chart series for one user-selected CSV path (UTF-16 on Windows).
CORE_API int Core_GetTrendFile(const wchar_t* filePath, char* outJson, int outCap);

// One named action ("OUT1_ON", "STOP_TEST", "MODE_TEMP_CAL", ...).
// argsJson may be NULL or an object, e.g. {"value":"0001"}.
CORE_API int Core_Action(const char* act, const char* argsJson, char* outJson, int outCap);
CORE_API int Core_StartTest(char* outJson, int outCap);
CORE_API int Core_StopTest(char* outJson, int outCap);

// ---- 自动化流程（src/auto/，与 business/ 独立）----
// 流程定义来自 config\auto_flows.json。flowId 例如 "MAIN"、"TEMP_CAL"。
// 返回 0 成功；5 = 设备忙（已有流程在跑）；其余见文件头返回码。
CORE_API int  Core_AutoStart(const char* flowId, char* outJson, int outCap);
// 外部强制停止：立即返回，收尾在 auto 线程里做；进度用 Core_AutoState 轮询。
CORE_API void Core_AutoStop(void);
// Reloads config\auto_flows.json while no automation is running.
CORE_API int  Core_AutoReload(char* outJson, int outCap);
// {"ok":true,"simulation":..,"busy":..,"run":{...},"flows":[...]}
CORE_API int  Core_AutoState(char* outJson, int outCap);

// Positioning: valuesJson is an array of 8 words, DECIMAL strings (the old Form1C
// textboxes were decimal; HEX4W2 turned them into hex only for the frame).
CORE_API int Core_SendPosition(const char* valuesJson, char* outJson, int outCap);
// Writes positioning keys back to IniSetting.ini ([Parameter], GBK):
// keysJson = {"SCANSHUC11":"4220",...,"SCANSHUC18":"227"}. Engine reloads the file.
CORE_API int Core_SaveIni(const char* keysJson, char* outJson, int outCap);

// ---- Report chain (手动试验 → CSV → Excel 报告) ----
// Starts / stops the 17+1 column report CSV written while the test runs.
// Reply: {"ok":true,"data":{"path":"...","rows":N,"active":true}}
CORE_API int Core_StartReport(char* outJson, int outCap);
CORE_API int Core_StopReport(char* outJson, int outCap);
// Sets the old Form1D LabelJILU stage (0..12) recorded in column 18. No stage
// machine is wired yet, so this is only called when one exists.
CORE_API int Core_SetReportStage(int stage, char* outJson, int outCap);
// Builds the Excel report from csvPath ("" => newest data\rpt_*.csv) through
// config\make_report.ps1 + Excel COM. Blocks until the file is written.
// Reply: {"ok":true,"data":{"path":"...\\Ui\\data\\RYREPT2\\<stamp>.xlsx"}}
CORE_API int Core_MakeReport(const char* csvPath, char* outJson, int outCap);

#ifdef __cplusplus
}
#endif



