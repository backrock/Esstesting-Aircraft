# Esstesting-Aircraft
燃油检测上位机（航空燃油软管火焰冲击试验台）

## 项目结构

- `AeroFuelDetect/CppService/`：C++ 设备、采集、状态、CSV、日志和报告引擎。WPF 在进程内加载 `CommonLib.dll`；`CppService.exe` 是用于自检和现场诊断的无界面程序，不是常驻服务。
- `AeroFuelDetect/WpfUiClient/`：WPF 用户界面，通过 P/Invoke 调用 C++ 导出接口。
- `AeroFuelDetect/Doc/`：代码结构、协议、现场验证和自动流程安全门文档。

当前自动流程配置为 fail-closed；启用前仍须完成硬件安全前置条件的实现和现场验证。

## 构建与自检

```powershell
cd AeroFuelDetect\CppService
.\build.ps1
.\bin\CppService.exe --selftest
.\bin\CppService.exe --frames

cd ..\WpfUiClient
dotnet build WpfAppUI.csproj -c Debug -p:Platform=x64
```

## 运行

运行 WPF 应用即可；它从 exe 目录下的 `config\service.json` 加载配置。`simulate=true` 时使用仿真后端，不访问设备。连接真实设备前，须核对 PLC 和采集配置、量程标定以及现场安全条件。

项目说明见 `AeroFuelDetect/Doc/代码结构手册.md`、`AeroFuelDetect/Doc/自动流程复审修复记录.md` 和协议文档。
