#pragma once
// CommonLib.dll public interface consumed by the WPF client through P/Invoke.
//
// The WPF process loads this DLL and calls it directly - there is no server
// process, no named pipe and no publish/subscribe. The DLL itself owns the serial
// ports, the PLC protocol, the test state machine and logging.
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
// ============================================================================
// 返回码（数值固定，WPF 侧已按这些值做分支，改数值会直接打断界面逻辑）：
//   0 OK            成功
//   1 ERR_RUNTIME   引擎没启动 / 启动失败
//   2 ERR_BUFFER    outJson 缓冲区不够
//   3 ERR_ARG       参数错误（JSON 坏了、动作名为空…）
//   4 ERR_IO        文件/进程/内部故障
//   5 ERR_DEVICE_BUSY 台架正在跑别的流程（设备忙）
//   6 ERR_TIMEOUT   设备或脚本超时没应答
//   7 ERR_OFFLINE   设备/串口没连上
//   8 ERR_REJECTED  设备拒绝（写开关关闭、白名单外地址…）
// 失败时除返回码外，还会往 outJson 写 {"ok":false,"code":"E_...","message":"..."}，
// 并始终设置 Core_LastError() 供界面直接显示。
// ============================================================================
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
// Run flags, action catalog, position start address.
CORE_API int Core_GetState(char* outJson, int outCap);
// Global config (simulate / write_enabled / channel config).
CORE_API int Core_GetConfig(char* outJson, int outCap);
// Log ring: {"ok":true,"data":{"cursor":N,"lines":[{"id":..,"text":".."}]}}
CORE_API int Core_GetLogs(long long sinceId, char* outJson, int outCap);

// One named action ("OUT1_ON", "STOP_TEST", "MODE_TEMP_CAL", ...).
// argsJson may be NULL or an object, e.g. {"value":"0001"}.
CORE_API int Core_Action(const char* act, const char* argsJson, char* outJson, int outCap);
CORE_API int Core_StartTest(char* outJson, int outCap);
CORE_API int Core_StopTest(char* outJson, int outCap);

// Positioning: valuesJson is an array of 8 words, DECIMAL strings (the old Form1C
// textboxes were decimal; HEX4W2 turned them into hex only for the frame).
CORE_API int Core_SendPosition(const char* valuesJson, char* outJson, int outCap);

// 报告与 Excel 导出全部归 WPF：C++ 不再产出任何 CSV，也不再提供报告接口。

#ifdef __cplusplus
}
#endif



