#pragma once
#include <atomic>
#include <condition_variable>
#include <mutex>
#include <string>
#include <thread>

#include "auto/flow_spec.h"
#include "util/json_min.h"

namespace autoflow {

enum class Phase { Idle = 0, Running = 1, Stopping = 2, Done = 3, Stopped = 4, FatalStop = 5 };
const char* PhaseName(Phase p);

class FlowRunner {
public:
    ~FlowRunner();
    void Init(FlowHooks hooks);
    bool Start(const FlowDef& def, std::string& err);
    void RequestStop();
    void StopAndJoin();
    bool Busy() const { return run_.load(); }
    jsonx::Value State() const;

private:
    void Loop();
    void LoopBody();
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
    std::mutex lifecycleMu_;
    std::condition_variable stopCv_;
    Phase phase_ = Phase::Idle;
    int stepIndex_ = -1;
    std::string stepName_;
    std::string reason_;
    long long startedMs_ = 0;
    long long endedMs_ = 0;
};

} // namespace autoflow
