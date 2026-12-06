#pragma once
// 运行期配置"三份、三个目录"的读取入口。
//
// 2026-12-06：配置按所有者拆开，各有各的目录，谁也不读别人的文件：
//   Engine\config\core.json     调度自己的（日志/数据目录/报告/节拍/自动化/试验参数）
//   Serial\config\serial.json   COM2 串口、PLC、模拟量模块、动作表
//   Modbus\config\modbus.json   Modbus TCP 三台模块
//
// 进程还没拆之前，三者要合成一个运行视图给现有代码用；拆进程之后，
// 每个进程只调用 LoadOne 读自己那份，LoadBundle 直接删掉。
#include <string>
#include "util/json_min.h"

namespace config {

// <dll/exe 所在目录>\Engine\config\core.json
std::string DefaultCorePath();

// core.json 往上两级 = 交付根目录（bin）。
std::string BundleRootOf(const std::string& corePath);

// 读一份 json 文件。
bool LoadOne(const std::string& path, jsonx::Value& out, std::string& err);

// 读 core.json，再把 Serial/Modbus 两份按顶层键合并进来。
bool LoadBundle(const std::string& corePath, jsonx::Value& out, std::string& err);

} // namespace config
