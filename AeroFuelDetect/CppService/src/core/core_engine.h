#pragma once
// In-process business engine.
//
// There is no service process and no IPC: the WPF client loads CommonLib.dll and
// calls Core_* directly. Everything below runs inside the WPF process:
//   - serial ports, Host Link / FINS frames, Modbus RTU
//   - test session state (acquisition thread), alarms
//   - CSV writing, logging
//   - 设备线程（DevBus）：串口句柄的唯一所有者，见 device/device_bus.h
//   - 自动化流程执行器（FlowRunner）：见 auto/flow_runner.h
#include <atomic>
#include <map>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "auto/flow_loader.h"
#include "auto/flow_runner.h"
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
    // Trend series for the chart page. source: "history" reads the migrated
    // legacy CSVs (Assets\Legacy\Samples); "sim" (or history with no usable rows)
    // returns a generated 6 minute curve so the UI can be demonstrated without
    // hardware and without a real test record.
    std::string TrendJson(const std::string& source);
    const std::map<std::string, std::string>& Ini() const { return ini_; }

    device::FuelDevice& Device() { return dev_; }
    device::ModbusHub& Modbus() { return modbus_; }
    DetectFlow& Flow() { return flow_; }
    CommandRouter& Router() { return router_; }
    device::DevBus& Bus() { return bus_; }
    autoflow::FlowRunner& AutoRun() { return autoRun_; }
    const autoflow::FlowCatalog& AutoCatalog() const { return autoCat_; }

    // ---- 自动化流程（独立模块 src/auto/）----
    bool StartAutoFlow(const std::string& flowId, std::string& err);
    // 外部强制停止：只置标志，立即返回（不发帧、不排队）。
    void StopAutoFlow();
    // {"phase":...,"flowId":...,"step":...,"flows":[{"id","title","enabled"}]}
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
    autoflow::FlowRunner autoRun_;
    autoflow::FlowCatalog autoCat_;
    business::ActionMap autoActions_;      // 与 CommandRouter 同一份动作表（只读复用）
    mutable std::mutex autoMu_;

    std::map<std::string, std::string> ini_;
    std::string iniPath_;

    // ---- 流程级落盘与报告 ----
    // 每条流程跑完（正常结束/手动停止/异常）都收数据 CSV 并出一份 xlsx。
    // 报告生成走子进程，不占流程线程；失败只记日志，不改变流程结论。
    void BuildAutoReport(int phase, const std::string& reason);
    std::string autoFlowId_;        // 当前流程 id，StartAutoFlow 时写入
    std::string autoDataCsv_;       // 本次流程的数据 CSV（rpt 宽表）
    std::string autoReportPath_;    // 最近一次生成的报告
    std::string autoReportErr_;     // 报告失败原因（空 = 成功或还没跑）
    bool autoSessionOpened_ = false; // 本次流程是否真的开过试验会话（有 START_TEST）
};
