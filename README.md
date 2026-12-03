# Esstesting-Aircraft
燃油检测上位机（航空燃油软管火焰冲击试验台）

## 目录

```
Esstesting-Aircraft/
├─ AeroFuelDetect/
│  ├─ CppService/        # C++ 业务服务：串口协议 + 采集 + 日志 + CSV + 命名管道
│  │  ├─ src/            # platform / protocol / device / business / core / storage / util
│  │  ├─ config/         # service.json（端口、站号、通道、量程、报警阈值）
│  │  ├─ build.ps1       # 免 CMake 的 MSVC 构建脚本，产物到 bin/
│  │  └─ CMakeLists.txt  # 可选 CMake 构建（同一套源码）
│  ├─ WpfUiClient/       # WPF 显示端：状态 / 操作 / 定位 / 曲线四页
│  ├─ Doc/               # 协议与实现文档
│  └─ Shared/            # 公共头文件
└─ README.md
```

## 分工

- `CppService.exe` 独占串口：COM2 → 欧姆龙 CP1H（Host Link），COM1 → 研华 ADAM（Modbus RTU 主站）。
- 采集、报警、日志、CSV 全在 C++ 侧完成；结果通过 `\\.\pipe\msgbus` 以单行 JSON 推给 UI。
- `CommonLib.dll` 是 IPC 客户端薄壳，WPF 通过 P/Invoke 调 `IpcClient_*`；WPF 进程不碰串口与文件。

## 构建与运行

```powershell
cd AeroFuelDetect\CppService
.\build.ps1
.\bin\CppService.exe --selftest     # 35 项协议自检
.\bin\CppService.exe --frames       # 打印每个 UI 动作对应的 Host Link 报文
.\bin\CppService.exe                # 起服务（config\service.json 默认 simulate=true）

cd ..\WpfUiClient
& "C:\Program Files\dotnet\dotnet.exe" build -c Debug
.\bin\Debug\net10.0-windows\WpfAppUI.exe
```

上真机前：`bin\config\service.json` 把 `"simulate"` 改 `false`，并按现场核对 `plc`（串口/单元号/地址编码）、`analog`（ADAM 站号与模块使能）、`channels`（两点标定）三段配置。

## 说明

- 实现细节、topic 号表、报文清单与待确认项见 `AeroFuelDetect/Doc/实现说明-CppService与WPF.md`。
- `Doc/IPC消息协议文档.md` 是早期设计稿（msgType 1/2/3/…），与当前 topic_id 协议不一致，仅供参考，勿作为实现依据。
- 默认配置为仿真后端，未接硬件；压力/流量标定值为占位，需现场标定后才有工程意义。
