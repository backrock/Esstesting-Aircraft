#pragma once
// ============================================================================
// 进程内业务引擎（CoreEngine，单例）
// ----------------------------------------------------------------------------
// 没有服务进程、没有 IPC：WPF 加载 CommonLib.dll 后直接调 Core_* 导出函数，
// 下面这些全部跑在 WPF 进程里：
//   - 串口、Host Link / FINS 帧、Modbus RTU、Modbus TCP
//   - 试验会话状态与采集线程
//   - 日志
//   - 设备线程（DevBus）：串口句柄的唯一所有者，见 device/plc/device_bus.h
//
// 线程模型：
//   UI 线程 -> Core_* -> CoreEngine::Call（apiMu_ 串行化，保证同一时刻只有一次
//   业务调用）-> CommandRouter -> DevBus -> 设备线程 -> FuelDevice -> 串口。
//   采集线程（DetectFlow）独立跑，只读设备，不占 apiMu_。
//
// 成员顺序有讲究：bus_ 必须晚于 dev_ 构造、早于 dev_ 析构（见文件末尾注释）。
// ============================================================================
// In-process business engine.
//
// There is no service process and no IPC: the WPF client loads CommonLib.dll and
// calls Core_* directly. Everything below runs inside the WPF process:
//   - serial ports, Host Link / FINS frames, Modbus RTU
//   - test session state (acquisition thread)
//   - logging
//   - 设备线程（DevBus）：串口句柄的唯一所有者，见 device/plc/device_bus.h
#include <atomic>
#include <map>
#include <mutex>
#include <string>
#include <vector>

#include "business/command_router.h"
#include "business/detect_flow.h"
#include "device/device_module.h"
#include "device/plc/device_bus.h"
#include "device/plc/fuel_device.h"
#include "device/modbus/modbus_hub.h"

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

    // 所有界面调用都走这里：传一个请求 JSON，回一个应答 JSON。
    // apiMu_ 保证串行，不允许多个 UI 调用同时进（PLC 只有一条串口）。
    std::string Call(const std::string& requestJson);

    // Convenience wrappers used by the C exports.
    std::string SnapshotJson();
    std::string StateJson();
    std::string LogsJson(long long since);

    plc::FuelDevice& Device() { return dev_; }
    modbus::ModbusHub& Modbus() { return modbus_; }
    DetectFlow& Flow() { return flow_; }
    CommandRouter& Router() { return router_; }
    plc::DevBus& Bus() { return bus_; }

private:
    CoreEngine();
    ~CoreEngine();
    CoreEngine(const CoreEngine&) = delete;
    CoreEngine& operator=(const CoreEngine&) = delete;

    // 设备模块注册表：Engine 只按这张表 Load/Open/Start/Stop，
    // 以后加 COM1/COM3/COM4 就是这里多注册一个模块，engine/router 一行不改。
    std::vector<module::DeviceModule*> modules_;

    mutable std::mutex apiMu_;      // 串行化 UI 调用（同一时刻只允许一个业务请求在处理）
    std::atomic<bool> running_{false};

    plc::FuelDevice dev_;
    modbus::ModbusHub modbus_;
    DetectFlow flow_;
    CommandRouter router_;

    // 设备线程必须比 dev_ 活得短：声明在 dev_ 之后，析构顺序反过来。
    plc::DevBus bus_;

};

