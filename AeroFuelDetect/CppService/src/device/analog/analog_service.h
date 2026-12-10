#pragma once
// ============================================================================
// COM1 服务（RS485 模拟量/仪表总线的独立持有者）
// ----------------------------------------------------------------------------
// 为什么要有这一层：
//   以前 AnalogBus 虽然是独立实现，但实例、开关时机、轮询节拍全都捏在
//   device/fuel_device（COM2 PLC 模块）手里，等于 COM2 决定 COM1 什么时候读。
//   现在由本类独占 AnalogBus：谁开、谁关、谁轮询，只在这里决定。
//
// 现状（2026-12-10）：五个模块在配置里全是 enabled:false，
// 所以本类在 Poll 里直接返回 false、一帧都不发，与拆开之前的行为完全一致。
// 现场接上仪表后只需把对应模块 enabled 改 true，不必动 COM2 任何代码。
//
// 与 COM2 的关系：零依赖。本类不 include fuel_device.h、不知道 PLC 存在；
// 反过来 fuel_device 也不再 include analog_bus.h。
// ============================================================================
// COM1 service: owns the analog/instrument bus, independently of the PLC.

#include <map>
#include <string>

#include "analog_bus.h"
#include "util/json_min.h"

namespace analog {

class AnalogService {
public:
    // simulate=true 时与原来一致：不打开、不轮询 COM1（仿真只跑 PLC 那一侧）。
    bool LoadConfig(const jsonx::Value& analogSection, const jsonx::Value& channelsSection,
                    bool simulate, std::string& err);

    bool Open();
    void Close();
    bool IsOpen() const { return bus_.IsOpen(); }

    // 轮询一轮并换算成工程值/原始值。
    // 返回 true 表示至少一台模块读成功；全 disabled 或 simulate 时返回 false 且不碰串口。
    bool Poll(std::map<std::string, double>& eng, std::map<std::string, int>& raw,
              std::string& err);

    bool HasEnabledModule() const { return bus_.HasEnabledModule(); }
    const AnalogBus& Bus() const { return bus_; }

private:
    AnalogBus bus_;
    bool simulate_ = false;
};

} // namespace analog
