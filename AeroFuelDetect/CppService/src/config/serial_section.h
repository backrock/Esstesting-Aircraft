#pragma once
// ============================================================================
// 串口段配置解析（plc / analog 两段共用一套字段名）
// ----------------------------------------------------------------------------
// 以前这个函数住在 device/analog_bus.h 里，结果 fuel_device（COM2）只为了解析
// 自己那段 serial.json 就得 include COM1 的头文件——两个本该互不相干的设备
// 模块被一行配置解析绑在一起。挪到 config 层后，COM1 和 COM2 都只依赖这里。
// ============================================================================
// Serial-section parser shared by the PLC (COM2) and analog (COM1) buses.
#include <string>

#include "serial/serial_port.h"
#include "util/json_min.h"

namespace config {

platform::SerialConfig ParseSerialSection(const jsonx::Value& v, const std::string& defaultPort);

} // namespace config
