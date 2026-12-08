#pragma once
// In-process business engine.
//
// There is no service process and no IPC: the WPF client loads CommonLib.dll and
// calls Core_* directly. Everything below runs inside the WPF process:
//   - serial ports, Host Link / FINS frames, Modbus RTU
//   - test session state (acquisition thread)
//   - logging
//   - 设备线程（DevBus）：串口句柄的唯一所有者，见 device/device_bus.h
#include <atomic>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "business/action_map.h"
#include "business/command_router.h"
#include "business/detect_flow.h"
#include "device/device_bus.h"
#include "device/fuel_device.h"
#include "device/modbus_hub.h"
#include "util/json_min.h"

class CoreEngine {
public:
    static CoreEngine& Instance();

    // Loads config (empty => search next to the DLL), opens the device, starts
    // the acquisition thread. Safe to call twice.
    bool Start(const std::string& cfgPathHint, std::string& err);
    void Stop();
    bool Running() const { return running_.load(); }

    // 原始地址/值写入的诊断开关，默认 false。只有 main.cpp 看到
    // --allow-raw-write 时才打开；正常 UI 调用永远走白名单。
    void SetAllowRawWrite(bool v) { router_.SetAllowRawWrite(v); }

    // Every UI call funnels through here: one request object in, one reply object out.
    std::string Call(const std::string& requestJson);

    // Convenience wrappers used by the C exports.
    std::string SnapshotJson();
    std::string StateJson();
    std::string ConfigJson();
    std::string LogsJson(long long since);

    device::FuelDevice& Device() { return dev_; }
    device::ModbusHub& Modbus() { return modbus_; }
    DetectFlow& Flow() { return flow_; }
    CommandRouter& Router() { return router_; }
    device::DevBus& Bus() { return bus_; }

private:
    CoreEngine() = default;
    ~CoreEngine();
    CoreEngine(const CoreEngine&) = delete;
    CoreEngine& operator=(const CoreEngine&) = delete;

    mutable std::mutex apiMu_;      // serialises UI calls against each other
    std::atomic<bool> running_{false};

    device::FuelDevice dev_;
    device::ModbusHub modbus_;
    DetectFlow flow_;
    CommandRouter router_;

    // 设备线程必须比 dev_ 活得短：声明在 dev_ 之后，析构顺序反过来。
    device::DevBus bus_;

};

