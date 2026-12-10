// device/analog_service.cpp — COM1 独占者实现，见 analog_service.h 的说明。
#include "analog_service.h"

#include <vector>

#include "util/logger.h"

namespace analog {

bool AnalogService::LoadConfig(const jsonx::Value& analogSection,
                               const jsonx::Value& channelsSection,
                               bool simulate, std::string& err) {
    simulate_ = simulate;
    err.clear();
    // 模块表与通道标定全部交给 AnalogBus：本类只决定什么时候叫它。
    return bus_.LoadConfig(analogSection, channelsSection, err);
}

bool AnalogService::Open() {
    // 仿真模式原来就不碰 COM1（FuelDevice::Open 在 simulate 下直接返回 true），保持一致。
    if (simulate_) return true;
    // 全 disabled 时不用开串口，跨过 AnalogBus::Open 的"跳过"分支，语义更直白。
    if (!bus_.HasEnabledModule()) return true;
    return bus_.Open();
}

void AnalogService::Close() { bus_.Close(); }

bool AnalogService::Poll(std::map<std::string, double>& eng, std::map<std::string, int>& raw,
                         std::string& err) {
    eng.clear();
    raw.clear();
    err.clear();
    // 与拆分前严格一致：仿真不读、全 disabled 不读（原来 ReadOnce 在这两种情况下也是空转）。
    if (simulate_ || !bus_.HasEnabledModule()) return false;

    std::map<std::string, std::vector<int>> moduleValues;
    const bool any = bus_.ReadOnce(moduleValues, err);
    bus_.ConvertAll(moduleValues, eng, raw);
    if (!err.empty()) {
        // 沿用原来的日志口径：只在失败时留一行，成功不刷屏。
        util::Logger::SerialLog().Warn("AI 部分模块未读到: " + err);
    }
    return any;
}

} // namespace analog
