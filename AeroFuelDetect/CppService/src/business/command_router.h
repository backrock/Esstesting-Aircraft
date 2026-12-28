#pragma once
// Handles the direct-call RPC requests coming from CommonLib.dll.
//
// Protocol knowledge lives here (and in device/plc/action_table.cpp), never in the UI:
// the UI sends {"cmd":"act","act":"OUT1_ON"} and this class decides which register,
// value and frame that means. Replies are single-line JSON: {"ok":true,"data":{...}}.
#include <map>
#include <atomic>
#include <condition_variable>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include "device/plc/action_table.h"
#include "business/detect_flow.h"
#include "device/device_module.h"
#include "device/plc/device_bus.h"
#include "util/json_min.h"

class CommandRouter {
public:
    // 路由只管调度与动作名，不再持有 FuelDevice：设备属性（是否仿真、写开关等）
    // 一律问设备总线 DevBus，避免路由依赖 plc 设备实现。
    void Init(DetectFlow* flow);

    // 设备线程（DevBus）。所有读写都必须投队列，由它独占串口执行；
    // 总线没在跑就直接拒绝，绝不退回 dev_ 直调（那条备用写路径已删除）。
    // 动作表跟着总线一起接过来：表归设备模块独有，路由只借指针，不再自己建一份。
    void SetBus(plc::DevBus* bus) { bus_ = bus; table_ = bus ? &bus->Actions() : nullptr; }

    // 各设备模块的一行状态：快照里附加 "modules" 段（只做展示，扁平字段不变）。
    void SetModules(const std::vector<module::DeviceModule*>* m) { modules_ = m; }

    // 原始地址/值写入只给台架诊断用；默认关闭。只有 CppService.exe 带
    // --allow-raw-write 时 CoreEngine 才会打开它。
    void SetAllowRawWrite(bool v) { allowRawWrite_ = v; }

    // Called from the IPC reader thread: request line in, reply line out.
    // 仅保留给同步调用方（Core_Action / 命令行诊断）；界面新路径走 Submit。
    std::string HandleRequest(const std::string& requestLine);

    // ------------------------------------------------------------------
    // 提交路径：分配结果槽、入任务队列、立刻返回 token（0 = 被拒）。
    // 分配槽在调用线程上完成（微秒级）；真正的处理在分发线程。
    unsigned int Submit(const std::string& requestLine);

    // 分发线程生命周期，由 CoreEngine::Start/Stop 调用。
    bool StartDispatch();
    void StopDispatch();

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

    // ---- 提交路径的私有实现 ----
    void DispatchLoop();
    void ProcessSubmittedTask(unsigned int token, const std::string& requestLine);
    void HandleSubmittedAct(const std::string& name, const jsonx::Value* content, unsigned int token);
    void NoteSubmitted(const std::string& text);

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

    plc::DevBus* bus_ = nullptr;
    DetectFlow* flow_ = nullptr;
    const std::vector<module::DeviceModule*>* modules_ = nullptr;
    bool allowRawWrite_ = false;

    // 动作表：只借设备模块那一份（SetBus 时取），路由自己不持有实例。
    const plc::ActionMap* table_ = nullptr;

    // 日志环：UI 轮询 "logs?since=<cursor>"，不推送。
    mutable std::mutex logMu_;
    std::deque<std::pair<unsigned long long, std::string>> logRing_;
    unsigned long long logSeq_ = 0;

    mutable std::mutex mu_;
    std::string lastAction_;
    int lastActionCode_ = 0;

    // ---- 提交路径：一条任务队列 + 一条分发线程（不等结果）----
    std::thread dispatch_;
    std::mutex taskMu_;
    std::condition_variable taskCv_;
    std::deque<std::pair<unsigned int, std::string>> tasks_;   // token + 原始请求行
    bool dispatchRunning_ = false;
    static constexpr size_t kMaxTasks = 256;
};

