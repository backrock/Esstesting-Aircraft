#pragma once
// 通用路径与文本读取。工程放在中文目录下，MSVC 窄字符 CRT 打不开这类路径，
// 所以所有文件操作都先转 UTF-16 再交给 Win32 / util::FopenUtf8。
//
// 2026-12-06：从 core_engine.cpp 的匿名 namespace 提出来，供 core / tools / 其它模块共用，
// 避免每个模块各自再写一份 ToWide / ModuleDir。
#include <string>

namespace util {

std::string ToUtf8(const std::wstring& w);
std::wstring ToWide(const std::string& utf8);

// 已加载 DLL 所在目录（不是宿主 exe 的目录）：配置、日志、数据都放它旁边。
// 取不到 CommonLib.dll 时退回宿主 exe 目录。
std::string ModuleDir();

bool IsRelativePath(const std::string& p);
std::string JoinPath(const std::string& a, const std::string& b);
std::string ParentDirOf(const std::string& path);

// 2026-12-06：四目录布局写死在这里，配置里不再出现这些"自己写、自己读"的路径。
// 相对的是已加载 DLL 所在目录（bin），不是宿主 exe 的当前工作目录。
std::string EngineConfigDir();   // <bin>\Engine\config
std::string EngineLogDir();      // <bin>\Engine\logs
std::string EngineDataDir();     // <bin>\Engine\data

// 2026-12-08：模块各自的落盘位置。串口与 Modbus 的日志不再挤进 Engine\logs。
std::string SerialLogDir();      // <bin>\Serial\logs
std::string ModbusLogDir();      // <bin>\Modbus\logs
std::string SerialConfigDir();   // <bin>\Serial\config
std::string ModbusConfigDir();   // <bin>\Modbus\config

// 整份读成字符串（二进制安全，不做换行转换）。ok=false 表示打不开。
std::string ReadTextUtf8(const std::string& path, bool& ok);

} // namespace util
