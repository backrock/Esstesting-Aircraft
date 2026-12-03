# AeroFuelDetect

燃油软管火焰冲击试验台上位机。**WPF 进程内直接加载 CommonLib.dll，没有服务进程、没有命名管道、没有订阅发布。**

## 分层

- `CppService/`（编译产物 `CommonLib.dll`）：全部业务与协议在 C++ 里
  - `src/core/core_engine.*`：引擎本体（设备、采集线程、状态机、时序、报警、CSV、日志）
  - `src/core/core_api.*`：给 WPF 的 C 导出（`Core_Start` / `Core_GetSnapshot` / `Core_Action` / `Core_SendPosition` / `Core_GetLogs` …）
  - `src/protocol/*`：Host Link FINS(FA) 帧、Modbus RTU
  - `src/business/*`：命名动作表、时序执行器、指令路由、采集流程
- `CppService.exe`：同一引擎的无界面外壳，用于 `--selftest` / `--frames` / `--ports` / 现场调试。
- `WpfUiClient/`：只有显示。`Interop/CoreApi.cs` 是 P/Invoke 声明，`Interop/CoreBridge.cs` 每 500 ms 拉一次快照。页面里不允许出现寄存器地址或帧。
- `Assets/Legacy/`：从旧 VB/C# 工程迁过来的 `IniSetting.ini`、`检测报告.xlsx`、`RYTestReport1~4.xlsx`、旧 CSV 样本。
- `Doc/`：`旧工程协议与报文对照.md`（帧与 DM 词表）、`旧工程页面与新工程对照.md`（页面缺口清单）、`实现说明-CppService与WPF.md`。

## 构建

```
powershell -File CppService\build.ps1        # CommonLib.dll + CppService.exe -> CppService\bin
dotnet build WpfUiClient                    # WpfAppUI.exe（自动带上 DLL 与 config）
```

自检：`CppService.exe --selftest`（协议/JSON，离线）；`CppService.exe --frames` 打印全部报文。

## 运行

WPF 直接运行即可：`Core_Start` 会在 exe 目录找 `config\service.json`，数据落 `data\`，日志落 `logs\`。
`simulate=true` 时走仿真后端，不碰串口；上机时改 `false` 并确认 COM1/COM2 与 PLC 在线。
