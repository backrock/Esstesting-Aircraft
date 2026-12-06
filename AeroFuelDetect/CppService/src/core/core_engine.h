#pragma once
// In-process business engine.
//
// There is no service process and no IPC: the WPF client loads CommonLib.dll and
// calls Core_* directly. Everything below runs inside the WPF process:
//   - serial ports, Host Link / FINS frames, Modbus RTU
//   - test session state (acquisition thread)
//   - CSV writing, logging
//   - 设备线程（DevBus）：串口句柄的唯一所有者，见 device/device_bus.h
//   - 自动化流程执行器（FlowRunner）：见 auto/flow_runner.h
#include <atomic>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "auto/auto_session.h"
#include "auto/flow_loader.h"
#include "auto/flow_runner.h"
#include "business/action_map.h"
#include "business/command_router.h"
#include "business/detect_flow.h"
#include "config/ini_store.h"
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

    // Every UI call funnels through here: one request object in, one reply object out.
    std::string Call(const std::string& requestJson);

    // Convenience wrappers used by the C exports.
    std::string SnapshotJson();
    std::string StateJson();
    std::string ConfigJson();
    std::string LogsJson(long long since);
    // Raw IniSetting.ini contents (the bench file, GBK decoded): Form1B/1C/1D
    // fields, positioning coordinates and the 5 minute test length come from here.
    std::string IniJson();
    // Writes the given keys back into IniSetting.ini ([Parameter], GBK) and reloads
    // the in-memory copy. This is what old Form1C BAOCHUN3 did when 保存 was pressed.
    bool SaveIniValues(const std::vector<std::pair<std::string, std::string>>& kvs, std::string& err);
    // Trend series for the chart page. "history" prefers finalized report CSVs,
    // then session/legacy data; "sim" (or history with no usable rows) returns a
    // generated 6 minute curve for demonstration without a real test record.
    std::string TrendJson(const std::string& source);
    // Load one user-selected CSV (report/legacy or session format).
    std::string TrendFileJson(const std::wstring& filePath);
    const std::map<std::string, std::string>& Ini() const { return ini_.Values(); }

    device::FuelDevice& Device() { return dev_; }
    device::ModbusHub& Modbus() { return modbus_; }
    DetectFlow& Flow() { return flow_; }
    CommandRouter& Router() { return router_; }
    device::DevBus& Bus() { return bus_; }

    // ---- 自动化流程（独立模块 src/auto/）----
    bool StartAutoFlow(const std::string& flowId, std::string& err);
    bool ReloadAutoCatalog(std::string& err);
    // 外部强制停止：只置标志，立即返回（不发帧、不排队）。
    void StopAutoFlow();
    // Includes active step state and each configured flow's stepDetails for UI progress.
    jsonx::Value AutoState() const;

private:
    CoreEngine() = default;
    ~CoreEngine();
    CoreEngine(const CoreEngine&) = delete;
    CoreEngine& operator=(const CoreEngine&) = delete;

    // 把一条步骤变成真实的设备请求（auto 模块只调它，不认寄存器）。
    autoflow::ActResult RunAutoAction(const autoflow::FlowStep& step, bool safety);
    bool AutoChannel(const std::string& name, double& out) const;
    void AutoLog(const std::string& text);
    void WireAutoHooks();

    mutable std::mutex apiMu_;      // serialises UI calls against each other
    std::atomic<bool> running_{false};

    device::FuelDevice dev_;
    device::ModbusHub modbus_;
    DetectFlow flow_;
    CommandRouter router_;

    // 设备线程必须比 dev_ 活得短：声明在 dev_ 之后，析构顺序反过来。
    device::DevBus bus_;
    // 自动化整块（流程表 + 执行器 + 本次运行身份）在 auto/auto_session；
    // 这里只留"发令"和动作/通道/日志三个 hook。
    autoflow::AutoSession auto_;
    // 与 CommandRouter 同一份动作表（只读复用）
    business::ActionMap autoActions_;

    // IniSetting.ini 的持有者与"表单口径"组装都在 config/ini_store，核心只转调。
    config::IniStore ini_;

    // 2026-12-06：流程级落盘状态（当前流程 id、数据 CSV 名）已随自动化整块
    // 搬进 autoflow::AutoSession；报告仍只由界面按钮生成。此处不再保留。
};

