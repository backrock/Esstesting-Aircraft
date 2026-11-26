# AeroFuelDetect scaffold

初始工程骨架，按“C++ 业务服务 + WPF UI”分层。C++ 设备通信、采集算法、存储和完整 IPC 帧读写仍需结合真实设备协议补齐；当前不应直接用于生产检测。

## 工程结构
- `CppService/`：Windows C++17 业务服务与命名管道服务骨架。
- `WpfUiClient/`：.NET 8 WPF 客户端、MVVM 和 IPC 客户端骨架。
- `Doc/IPC消息协议文档.md`：消息编号与帧格式约定。

## 构建
- C++：在 Windows 上使用 CMake 3.20+ 和支持 C++17 的 MSVC 编译器构建 `CppService`。
- WPF：在 Windows 上使用 .NET 8 SDK 执行 `dotnet build WpfUiClient/AeroFuelWpf.csproj`。

> 当前 IPC 服务端的接收/发送帧处理与设备驱动尚为 TODO。先完成服务端协议实现、设备协议确认及硬件联调，再进行端到端运行验证。
