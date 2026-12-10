#pragma once
// ============================================================================
// 时间工具（从 device/fuel_device.h 提出来的公共函数）
// ----------------------------------------------------------------------------
// 以前 NowMs() 声明在 device/fuel_device.h、实现在 fuel_device.cpp，
// 结果 modbus_hub.cpp 只为了一个取时间戳的函数就得 include 整个 PLC 设备头，
// 等于让 Modbus TCP 模块硬依赖 COM2 的实现。提出来后任何模块都能单独用。
// ============================================================================
// Shared clock helper: milliseconds since epoch.

namespace util {

// Milliseconds since epoch (system clock, not monotonic).
long long NowMs();

} // namespace util
