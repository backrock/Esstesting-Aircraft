#pragma once
// Handles the direct-call RPC requests coming from CommonLib.dll.
//
// Protocol knowledge lives here (and in business/action_map.cpp), never in the UI:
// the UI sends {"cmd":"act","act":"OUT1_ON"} and this class decides which register,
// value and frame that means. Replies are single-line JSON: {"ok":true,"data":{...}}.
#include <atomic>
#include <map>
#include <deque>
#include <mutex>
#include <string>
#include "business/action_map.h"
#include "business/detect_flow.h"
#include "device/fuel_device.h"
#include "util/json_min.h"

class CommandRouter {
public:
    void Init(device::FuelDevice* dev, DetectFlow* flow);
    void Configure(const jsonx::Value& cfg);

    // IniSetting.ini values (owned by CoreEngine). Used for positioning defaults.
    void SetIni(const std::map<std::string, std::string>* ini) { ini_ = ini; }

    // Called from the IPC reader thread: request line in, reply line out.
    std::string HandleRequest(const std::string& requestLine);

    // Appends a line to the log ring the UI polls with {"cmd":"logs"}.
    void Log(const std::string& text);

    jsonx::Value ButtonState() const;
    jsonx::Value GlobalConfig() const;

    // 自动时序已于 2026-12-01 整体删除（现场口径：任何情况下都不自动控制设备）。
    // 这两个字段保持存在、恒为空，只为不改变快照/CSV 的结构。
    std::string SequenceTag() const { return std::string(); }

private:
    std::string Reply(const jsonx::Value& data);
    std::string ErrorReply(const std::string& error);

    bool ExecuteAct(const std::string& name, const jsonx::Value* content, jsonx::Value* resultOut);
    bool HandleLegacyAction(const jsonx::Value& content);
    void HandleStartTest();
    void HandleStopTest();
    void ReportWrite(const device::PlcOpResult& r, const std::string& target);
    void ReportActionResult(bool ok, int code, const std::string& act,
                            const std::string& target, const std::string& detail);

    const std::map<std::string, std::string>* ini_ = nullptr;
    device::FuelDevice* dev_ = nullptr;
    DetectFlow* flow_ = nullptr;

    business::ActionMap actions_;

    std::string startRegister_;   // empty => no PLC write on test start (address unknown)
    unsigned int startValue_ = 1;
    std::string stopRegister_ = "001F";
    unsigned int stopValue_ = 1;

    // Log ring: the UI polls "logs?since=<cursor>" instead of receiving pushes.
    mutable std::mutex logMu_;
    std::deque<std::pair<unsigned long long, std::string>> logRing_;
    unsigned long long logSeq_ = 0;

    mutable std::mutex mu_;
    std::string lastAction_;
    int lastActionCode_ = 0;
};

