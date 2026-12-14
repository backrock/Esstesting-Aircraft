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
//   UI 线程 -> Core_Submit -> CommandRouter::Submit（分槽 + 入队，立刻返回 token）
//   -> 一条分发线程 DispatchLoop -> DevBus 队列 -> 设备线程 -> FuelDevice -> 串口。
//   调用方自己按 token 轮询 Core_TakeResult；读接口（snapshot/state/logs）直读内存。
//   CoreEngine::Call 只剩同步诊断路径，apiMu_ 只护 Start/Stop/诊断，不是业务串行闸。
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

    // 同步诊断入口：请求在调用线程上当场执行完才返回。
    // 只留给 START_TEST / RESET 这类纯内存动作与命令行诊断；界面动作走 Submit。
    // apiMu_ 在这里只防"启动/停机/诊断"三者互撞，已经不是业务串行闸。
    std::string Call(const std::string& requestJson);

    // 提交路径：分配结果槽 + 入 Router 队列，立刻返回 token（0 = 被拒）。
    // 不持 apiMu_、不等设备；结果由 Core_TakeResult 按 token 取。
    unsigned int Submit(const std::string& requestJson);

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

    mutable std::mutex apiMu_;      // 只护 Start/Stop 与 Call 诊断路径；界面请求走 Submit，不受它约束
    std::atomic<bool> running_{false};

    plc::FuelDevice dev_;
    modbus::ModbusHub modbus_;
    DetectFlow flow_;
    CommandRouter router_;

    // 设备线程必须比 dev_ 活得短：声明在 dev_ 之后，析构顺序反过来。
    plc::DevBus bus_;

};

