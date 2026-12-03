#pragma once
// 自动化流程执行器：一条线程，跑一条 FlowDef。
//
// 它只做三件事：等、发动作、等条件。所有设备操作都通过 FlowHooks 交给宿主，
// 自己不认识串口、不认识 PLC，也不持有任何 I/O 锁。
//
// 停止语义（与界面按钮对应）：
//   RequestStop()  只置一个 atomic，立即返回，不排队 —— 界面点了马上变灰。
//   等待中的步骤 ≤50 ms 跳出；正在发帧的步骤要等这帧回完（物理上不能打断）。
//   跳出后先 cancelPending() 清掉排队的普通动作，再发白名单收尾（默认 STOP_TEST）。
#include <atomic>
#include <mutex>
#include <string>
#include <thread>

#include "auto/flow_spec.h"
#include "util/json_min.h"

namespace autoflow {

enum class Phase {
    Idle = 0,
    Running = 1,
    Stopping = 2,
    Done = 3,
    Stopped = 4,
    FatalStop = 5
};

const char* PhaseName(Phase p);

class FlowRunner {
public:
    ~FlowRunner();

    void Init(FlowHooks hooks) { hooks_ = std::move(hooks); }

    // 启动一条流程。已在运行时返回 false。
    bool Start(const FlowDef& def, std::string& err);

    // 外部强制停止：只置标志，立即返回。
    void RequestStop();

    // 等线程退出（最多约 stopBudget + 一帧时间）。CoreEngine::Stop 里必须调它。
    void StopAndJoin();

    bool Busy() const { return run_.load(); }

    // {"phase":"Running","flowId":"...","step":3,"stepName":"...","elapsedMs":1234,"reason":""}
    jsonx::Value State() const;

private:
    void Loop();
    void LoopBody();
    // true = 等待完成；false = 被停止打断
    bool WaitMs(int ms);
    enum class ExpectResult { Ok, Timeout, Stopped };
    ExpectResult WaitChannel(const FlowStep& step);
    void DoStop(const std::string& reason, bool sendSafety);

    void SetPhase(Phase p, const std::string& reason);
    void Log(const std::string& text) const;

    FlowHooks hooks_;
    FlowDef def_;
    std::thread th_;
    std::atomic<bool> run_{false};
    std::atomic<bool> stop_{false};

    mutable std::mutex mu_;
    Phase phase_ = Phase::Idle;
    int stepIndex_ = -1;
    std::string stepName_;
    std::string reason_;
    long long startedMs_ = 0;
    long long endedMs_ = 0;
};

} // namespace autoflow
