# AeroFuelDetect

燃油软管火焰冲击试验台上位机。**WPF 进程内直接加载 CommonLib.dll，没有服务进程、没有命名管道、没有订阅发布。**

## 分层

- `CppService/`（编译产物 `CommonLib.dll`）：全部业务与协议在 C++ 里
  - `src/core/core_engine.*`：引擎本体（设备、采集线程、状态机、时序、报警、CSV、日志）
  - `src/core/core_api.*`：给 WPF 的 C 导出（`Core_Start` / `Core_GetSnapshot` / `Core_Action` / `Core_Submit` / `Core_TakeResult` / `Core_GetLogs` …）
  - `src/protocol/*`：Host Link FINS(FA) 帧、Modbus RTU
  - `src/business/*`：命名动作表、时序执行器、指令路由、采集流程
- `CppService.exe`：同一引擎的无界面外壳，用于 `--selftest` / `--frames` / `--ports` / 现场调试。
- `WpfUiClient/`：负责界面与调用 C++ API，不处理协议细节。`Interop/CoreApi.cs` 是 P/Invoke 边界，`Interop/CoreBridge.cs` 每 3 秒拉一次快照和状态；`UiCommandRunner` 限制重复写命令进入后台队列，保留单独的安全停止/关闭通道。页面里不允许出现寄存器地址或帧。
- `Assets/Legacy/`：从旧 VB/C# 工程迁过来的 `IniSetting.ini`、`检测报告.xlsx`、`RYTestReport1~4.xlsx`、旧 CSV 样本。
- `Doc/`：`旧工程协议与报文对照.md`（帧与 DM 词表）、`旧工程页面与新工程对照.md`（页面缺口清单）、`实现说明-CppService与WPF.md`。

## 构建

```
powershell -File build_all.ps1              # x64 Debug，运行文件输出到 bin\
```

自检：`bin\CppService.exe --selftest`（离线）；`bin\CppService.exe --frames` 打印全部报文。
运行界面：`bin\WpfAppUI.exe`。`bin\` 下包含可执行文件、DLL、Debug 符号、运行库及配置；运行数据、日志和报告也以 `bin\` 为根目录。已有根目录配置会在缺失时复制到 `bin\config\`，不会被覆盖或删除。

左侧常驻“自动化流程”菜单包含“流程运行”和“流程配置”。配置页可编辑自动化总开关、单流程开关、流程名称、停止收尾预算/动作、步骤顺序、每步说明、等待毫秒数、INI 时长键、动作名/值、批量字和可选读数条件；运行页会展示说明、等待、动作含义和值。动作值和批量字使用16进制（如 `001F`）。例如添加一个 `waitMs=5000` 的等待步骤，再添加 `OUT2_ON` 动作即可表达等待 5 秒后点火。离开配置页会自动保存并热加载有效修改；无效修改会留作草稿，重新进入后可继续编辑，也可选择重新读取磁盘配置丢弃草稿。配置保存到 `bin\config\auto_flows.json` 并同步工程配置，自动化运行期间拒绝应用。自动流程只允许在 `simulate=true` 仿真模式运行；硬件模式由 C++ 引擎明确拒绝，直到硬件联锁、设备就绪反馈和停止确认完成验证。

②“曲线与采集”菜单新增“曲线（缩放平移）”试用页，使用开源 LiveCharts2（MIT）。该页沿用实时采集环形缓冲区和同一历史 CSV 选择/解析接口；滚轮缩放、拖动平移时间轴，压力/流量/温度三张图同步 X 轴范围，Y 轴自动适配。旧曲线页保持不变。

## 运行

WPF 直接运行即可：`Core_Start` 会在 exe 目录找 `config\service.json`，数据落 `data\`，日志落 `logs\`。
`simulate=true` 时走仿真后端，不碰串口；上机时改 `false` 并确认 COM1/COM2 与 PLC 在线。
