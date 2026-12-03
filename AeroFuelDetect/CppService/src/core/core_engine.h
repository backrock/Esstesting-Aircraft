#pragma once
// In-process business engine.
//
// There is no service process and no IPC: the WPF client loads CommonLib.dll and
// calls Core_* directly. Everything below runs inside the WPF process:
//   - serial ports, Host Link / FINS frames, Modbus RTU
//   - test session state machine, sequence runner, alarms
//   - CSV writing, logging
#include <atomic>
#include <map>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "business/command_router.h"
#include "business/detect_flow.h"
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
    std::map<std::string, std::string> ini_;
    std::string iniPath_;
};
