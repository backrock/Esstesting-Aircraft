#pragma once
// Handles the direct-call RPC requests coming from CommonLib.dll.
//
// Protocol knowledge lives here (and in device/plc/action_table.cpp), never in the UI:
// the UI sends {"cmd":"act","act":"OUT1_ON"} and this class decides which register,
// value and frame that means. Replies are single-line JSON: {"ok":true,"data":{...}}.
#include <map>
#include <deque>
#include <mutex>
#include <string>
#include "device/plc/action_table.h"
#include "business/detect_flow.h"
#include "device/device_module.h"
#include "device/plc/device_bus.h"
#include "device/plc/fuel_device.h"
#include "util/json_min.h"

class CommandRouter {
public:
    void Init(plc::FuelDevice* dev, DetectFlow* flow);

    // 设备线程（DevBus）。设置后所有写动作都投队列，由它独占串口执行；
    // 不设置时退回 dev_ 直写（只有单元测试/无引擎场景会这样）。
    void SetBus(plc::DevBus* bus) { bus_ = bus; }

    // 各设备模块的一行状态：快照里附加 "modules" 段（只做展示，扁平字段不变）。
    void SetModules(const std::vector<module::DeviceModule*>* m) { modules_ = m; }

    // 原始地址/值写入只给台架诊断用；默认关闭。只有 CppService.exe 带
    // --allow-raw-write 时 CoreEngine 才会打开它。
    void SetAllowRawWrite(bool v) { allowRawWrite_ = v; }

    // Called from the IPC reader thread: request line in, reply line out.
    std::string HandleRequest(const std::string& requestLine);

    // Appends a line to the log ring the UI polls with {"cmd":"logs"}.
    void Log(const std::string& text);
    // 同上，但按 WARN 落盘：回读失败/不一致、下发失败这类"该被看见"的行不能用 INFO 埋掉。
    void Warn(const std::string& text);

    jsonx::Value ButtonState() const;

private:
    std::string Reply(const jsonx::Value& data);
    std::string ErrorReply(const std::string& error);

    bool ExecuteAct(const std::string& name, const jsonx::Value* content, jsonx::Value* resultOut);
    bool HandleLegacyAction(const jsonx::Value& content);
    void HandleStartTest(const std::string& tag);
    void HandleStopTest();

    // 写动作的唯一出口。两条：有 DevBus 就投队列、由设备线程执行；没有才直连。
    // 传的是"动作名 + 参数"，地址/值/帧由 plc 模块查表决定（Router 不再解析地址）。
    plc::PlcOpResult ExecuteOnDevice(const std::string& tag, const std::string& act,
                                     const std::vector<unsigned int>& args, bool safety);
    // 仅诊断通道（--allow-raw-write）使用：直接给地址/值。
    plc::PlcOpResult WriteWord(const std::string& tag, unsigned int addr, unsigned int value, bool safety);
    plc::PlcOpResult WriteWords(const std::string& tag, unsigned int addr,
                                   const std::vector<unsigned int>& words, bool safety);
    void ReportWrite(const plc::PlcOpResult& r, const std::string& target);
    void ReportActionResult(bool ok, int code, const std::string& act,
                            const std::string& target, const std::string& detail);

    plc::FuelDevice* dev_ = nullptr;
    plc::DevBus* bus_ = nullptr;
    DetectFlow* flow_ = nullptr;
    const std::vector<module::DeviceModule*>* modules_ = nullptr;
    bool allowRawWrite_ = false;

    plc::ActionMap actions_;

    // 日志环：UI 轮询 "logs?since=<cursor>"，不推送。
    mutable std::mutex logMu_;
    std::deque<std::pair<unsigned long long, std::string>> logRing_;
    unsigned long long logSeq_ = 0;

    mutable std::mutex mu_;
    std::string lastAction_;
    int lastActionCode_ = 0;
};

