#include "auto/flow_runner.h"
#include <chrono>
#include <exception>

namespace autoflow {
namespace {
using Clock = std::chrono::steady_clock;
long long NowMs() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now().time_since_epoch()).count();
}
constexpr int kChannelPollMs = 100;
}

const char* PhaseName(Phase p) {
    switch (p) {
    case Phase::Idle: return "Idle";
    case Phase::Running: return "Running";
    case Phase::Stopping: return "Stopping";
    case Phase::Done: return "Done";
    case Phase::Stopped: return "Stopped";
    case Phase::FatalStop: return "FatalStop";
    }
    return "Idle";
}

FlowRunner::~FlowRunner() { StopAndJoin(); }
void FlowRunner::Init(FlowHooks hooks) {
    std::lock_guard<std::mutex> lk(lifecycleMu_);
    hooks_ = std::move(hooks);
}
void FlowRunner::Log(const std::string& text) const {
    try { if (hooks_.log) hooks_.log(text); } catch (...) { }
}
void FlowRunner::SetPhase(Phase p, const std::string& reason) {
    std::lock_guard<std::mutex> lk(mu_);
    phase_ = p; reason_ = reason;
    if (p == Phase::Done || p == Phase::Stopped || p == Phase::FatalStop) endedMs_ = NowMs();
}

bool FlowRunner::Start(const FlowDef& def, std::string& err) {
    std::lock_guard<std::mutex> life(lifecycleMu_);
    if (run_.load()) { err = "a flow is already running or finishing"; return false; }
    if (th_.joinable()) th_.join();
    if (def.steps.empty()) { err = "flow has no steps"; return false; }
    {
        std::lock_guard<std::mutex> lk(mu_);
        def_ = def; phase_ = Phase::Idle; stepIndex_ = -1; stepName_.clear(); reason_.clear();
        startedMs_ = 0; endedMs_ = 0;
    }
    stop_ = false;
    run_ = true;
    try { th_ = std::thread(&FlowRunner::Loop, this); }
    catch (const std::exception& e) { run_ = false; err = std::string("cannot create flow thread: ") + e.what(); return false; }
    Log("AUTO start: " + def_.id + " (" + def_.title + "), " + std::to_string(def_.steps.size()) + " step(s)");
    return true;
}

void FlowRunner::RequestStop() {
    if (!run_.load()) return;
    stop_.store(true);
    stopCv_.notify_all();
}
void FlowRunner::StopAndJoin() {
    RequestStop();
    std::lock_guard<std::mutex> life(lifecycleMu_);
    if (th_.joinable() && std::this_thread::get_id() != th_.get_id()) th_.join();
}

bool FlowRunner::WaitMs(int ms) {
    if (ms <= 0) return !stop_.load();
    std::unique_lock<std::mutex> lk(mu_);
    return !stopCv_.wait_for(lk, std::chrono::milliseconds(ms), [this] { return stop_.load(); });
}

FlowRunner::ExpectResult FlowRunner::WaitChannel(const FlowStep& step) {
    const auto deadline = step.expectTimeoutMs > 0
        ? Clock::now() + std::chrono::milliseconds(step.expectTimeoutMs)
        : Clock::time_point::max();
    while (!stop_.load()) {
        double v = 0.0;
        if (hooks_.channel && hooks_.channel(step.channel, v) && v >= step.minV && v <= step.maxV)
            return ExpectResult::Ok;
        if (Clock::now() >= deadline) return ExpectResult::Timeout;
        std::unique_lock<std::mutex> lk(mu_);
        stopCv_.wait_for(lk, std::chrono::milliseconds(kChannelPollMs), [this] { return stop_.load(); });
    }
    return ExpectResult::Stopped;
}

void FlowRunner::DoStop(const std::string& reason, bool sendSafety) {
    SetPhase(Phase::Stopping, reason);
    Log("AUTO stopping: " + reason);
    try { if (hooks_.cancelPending) hooks_.cancelPending(); } catch (...) { }
    if (!sendSafety) { SetPhase(Phase::Stopped, reason); return; }

    const auto deadline = Clock::now() + std::chrono::milliseconds(def_.stopBudgetMs > 0 ? def_.stopBudgetMs : 3000);
    for (const auto& name : def_.onStop) {
        if (name.empty()) continue;
        if (Clock::now() >= deadline) {
            SetPhase(Phase::FatalStop, "收尾超预算，设备状态未确认: " + name);
            return;
        }
        FlowStep s; s.name = "stop:" + name; s.act = name; s.value = 1;
        ActResult r;
        try { r = hooks_.act ? hooks_.act(s, true) : ActResult{false, "no act hook"}; }
        catch (const std::exception& e) { r = {false, e.what()}; }
        catch (...) { r = {false, "unknown exception"}; }
        if (!r.ok) {
            SetPhase(Phase::FatalStop, "收尾失败，设备状态未确认: " + name + " " + r.why);
            Log("AUTO FatalStop: on_stop " + name + " failed: " + r.why);
            return;
        }
    }
    SetPhase(Phase::Stopped, reason);
}

void FlowRunner::Loop() {
    try { LoopBody(); }
    catch (const std::exception& e) {
        DoStop(std::string("流程线程异常: ") + e.what(), true);
        SetPhase(Phase::FatalStop, std::string("流程线程异常，设备状态未确认: ") + e.what());
    }
    catch (...) {
        DoStop("流程线程发生未知异常", true);
        SetPhase(Phase::FatalStop, "流程线程异常，设备状态未确认");
    }
    int phase = 0;
    std::string why;
    {
        std::lock_guard<std::mutex> lk(mu_);
        phase = static_cast<int>(phase_); why = reason_;
    }
    try { if (hooks_.onFinish) hooks_.onFinish(phase, why); }
    catch (const std::exception& e) { SetPhase(Phase::FatalStop, std::string("结束回调失败: ") + e.what()); }
    catch (...) { SetPhase(Phase::FatalStop, "结束回调失败"); }
    run_ = false; // Stay busy through onFinish so another run cannot overwrite its state.
}

void FlowRunner::LoopBody() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        phase_ = Phase::Running; startedMs_ = NowMs(); endedMs_ = 0;
    }
    for (size_t i = 0; i < def_.steps.size(); ++i) {
        if (stop_.load()) { DoStop("用户停止", true); return; }
        const FlowStep& s = def_.steps[i];
        {
            std::lock_guard<std::mutex> lk(mu_);
            stepIndex_ = static_cast<int>(i);
            stepName_ = s.name.empty() ? ("step " + std::to_string(i + 1)) : s.name;
        }
        Log("AUTO step " + std::to_string(i + 1) + "/" + std::to_string(def_.steps.size()) + ": " + stepName_);
        if (s.waitMs > 0 && !WaitMs(s.waitMs)) { DoStop("用户停止", true); return; }
        if (stop_.load()) { DoStop("用户停止", true); return; }
        if (!s.act.empty()) {
            ActResult r = hooks_.act ? hooks_.act(s, false) : ActResult{false, "no act hook"};
            if (!r.ok) {
                DoStop("动作失败: " + s.act + " " + r.why, true);
                // Preserve stop failure details; do not overwrite a more serious reason.
                if (State().get("phase").asString() != "FatalStop")
                    SetPhase(Phase::FatalStop, "动作失败: " + s.act + " " + r.why);
                return;
            }
        }
        if (s.hasExpect) {
            const ExpectResult er = WaitChannel(s);
            if (er == ExpectResult::Stopped) { DoStop("用户停止", true); return; }
            if (er == ExpectResult::Timeout) {
                DoStop("等条件超时: " + s.channel, true);
                if (State().get("phase").asString() != "FatalStop")
                    SetPhase(Phase::FatalStop, "等条件超时: " + s.channel + "；设备状态未确认");
                return;
            }
        }
    }
    SetPhase(Phase::Done, "");
    Log("AUTO done: " + def_.id);
}

jsonx::Value FlowRunner::State() const {
    jsonx::Value v = jsonx::Value::MakeObject();
    std::lock_guard<std::mutex> lk(mu_);
    v.set("phase", PhaseName(phase_)); v.set("flowId", def_.id); v.set("title", def_.title);
    v.set("step", stepIndex_ + 1); v.set("stepCount", static_cast<int>(def_.steps.size()));
    v.set("stepName", stepName_); v.set("reason", reason_);
    const long long end = (phase_ == Phase::Done || phase_ == Phase::Stopped || phase_ == Phase::FatalStop)
        ? (endedMs_ > 0 ? endedMs_ : NowMs()) : (startedMs_ > 0 ? NowMs() : 0);
    v.set("elapsedMs", startedMs_ > 0 ? end - startedMs_ : 0);
    return v;
}

} // namespace autoflow
