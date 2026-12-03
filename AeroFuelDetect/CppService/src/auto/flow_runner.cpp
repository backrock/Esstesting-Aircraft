#include "auto/flow_runner.h"

#include <chrono>

namespace autoflow {
namespace {

long long NowMs() {
    using namespace std::chrono;
    return duration_cast<milliseconds>(system_clock::now().time_since_epoch()).count();
}

constexpr int kSliceMs = 50;          // 等待分片：停止响应 ≤ 50 ms
constexpr int kChannelPollMs = 100;   // 等条件时的轮询间隔

} // namespace

const char* PhaseName(Phase p) {
    switch (p) {
    case Phase::Idle:      return "Idle";
    case Phase::Running:   return "Running";
    case Phase::Stopping:  return "Stopping";
    case Phase::Done:      return "Done";
    case Phase::Stopped:   return "Stopped";
    case Phase::FatalStop: return "FatalStop";
    }
    return "Idle";
}

FlowRunner::~FlowRunner() {
    RequestStop();
    if (th_.joinable() && std::this_thread::get_id() != th_.get_id()) th_.join();
}

void FlowRunner::Log(const std::string& text) const {
    if (hooks_.log) hooks_.log(text);
}

void FlowRunner::SetPhase(Phase p, const std::string& reason) {
    std::lock_guard<std::mutex> lk(mu_);
    phase_ = p;
    reason_ = reason;
    if (p == Phase::Done || p == Phase::Stopped || p == Phase::FatalStop) {
        endedMs_ = NowMs();
    }
}

bool FlowRunner::Start(const FlowDef& def, std::string& err) {
    if (run_.load()) {
        err = "a flow is already running";
        return false;
    }
    if (th_.joinable()) th_.join();
    if (def.steps.empty()) {
        err = "flow has no steps";
        return false;
    }
    def_ = def;
    stop_ = false;
    {
        std::lock_guard<std::mutex> lk(mu_);
        phase_ = Phase::Idle;
        stepIndex_ = -1;
        stepName_.clear();
        reason_.clear();
        startedMs_ = 0;
        endedMs_ = 0;
    }
    run_ = true;
    th_ = std::thread(&FlowRunner::Loop, this);
    Log("AUTO start: " + def_.id + " (" + def_.title + "), " +
        std::to_string(def_.steps.size()) + " step(s)");
    return true;
}

void FlowRunner::RequestStop() {
    if (!run_.load()) return;
    if (!stop_.exchange(true)) {
        Log("AUTO stop requested");
    }
}

void FlowRunner::StopAndJoin() {
    RequestStop();
    if (th_.joinable() && std::this_thread::get_id() != th_.get_id()) th_.join();
}

bool FlowRunner::WaitMs(int ms) {
    int left = ms;
    while (left > 0) {
        if (stop_.load()) return false;
        const int slice = left > kSliceMs ? kSliceMs : left;
        std::this_thread::sleep_for(std::chrono::milliseconds(slice));
        left -= slice;
    }
    return !stop_.load();
}

FlowRunner::ExpectResult FlowRunner::WaitChannel(const FlowStep& step) {
    const long long t0 = NowMs();
    while (true) {
        if (stop_.load()) return ExpectResult::Stopped;
        double v = 0.0;
        if (hooks_.channel && hooks_.channel(step.channel, v)) {
            if (v >= step.minV && v <= step.maxV) return ExpectResult::Ok;
        }
        if (step.expectTimeoutMs > 0 && NowMs() - t0 >= step.expectTimeoutMs) {
            return ExpectResult::Timeout;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(kChannelPollMs));
    }
}

void FlowRunner::DoStop(const std::string& reason, bool sendSafety) {
    SetPhase(Phase::Stopping, reason);
    Log("AUTO stopping: " + reason);

    // 第一步：清掉队列里排着的普通动作，避免"停了还在发老动作"。
    if (hooks_.cancelPending) hooks_.cancelPending();

    if (!sendSafety) {
        SetPhase(Phase::Stopped, reason);
        return;
    }

    const long long deadline = NowMs() + (def_.stopBudgetMs > 0 ? def_.stopBudgetMs : 3000);
    for (const auto& name : def_.onStop) {
        if (name.empty()) continue;
        if (NowMs() > deadline) {
            SetPhase(Phase::FatalStop, "收尾超预算，未发完: " + name);
            Log("AUTO FatalStop: stop budget exhausted before " + name);
            return;
        }
        FlowStep s;
        s.name = "stop:" + name;
        s.act = name;
        s.value = 1;
        const ActResult r = hooks_.act ? hooks_.act(s, true)
                                       : ActResult{ false, "no act hook" };
        if (!r.ok) {
            SetPhase(Phase::FatalStop, "收尾失败: " + name + " " + r.why);
            Log("AUTO FatalStop: on_stop " + name + " failed: " + r.why);
            return;
        }
        Log("AUTO on_stop ok: " + name);
    }
    SetPhase(Phase::Stopped, reason);
}

void FlowRunner::Loop() {
    LoopBody();
    // 不管怎么结束（正常/停止/异常），都通知宿主一次：收数据、出报告。
    int phase = 0;
    std::string why;
    {
        std::lock_guard<std::mutex> lk(mu_);
        phase = static_cast<int>(phase_);
        why = reason_;
    }
    if (hooks_.onFinish) hooks_.onFinish(phase, why);
}

void FlowRunner::LoopBody() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        phase_ = Phase::Running;
        startedMs_ = NowMs();
        endedMs_ = 0;
    }

    for (size_t i = 0; i < def_.steps.size(); ++i) {
        if (stop_.load()) {
            DoStop("用户停止", true);
            run_ = false;
            return;
        }
        const FlowStep& s = def_.steps[i];
        {
            std::lock_guard<std::mutex> lk(mu_);
            stepIndex_ = static_cast<int>(i);
            stepName_ = s.name.empty() ? ("step " + std::to_string(i + 1)) : s.name;
        }
        Log("AUTO step " + std::to_string(i + 1) + "/" + std::to_string(def_.steps.size()) +
            ": " + (s.name.empty() ? std::string("(unnamed)") : s.name));

        if (s.waitMs > 0 && !WaitMs(s.waitMs)) {
            DoStop("用户停止", true);
            run_ = false;
            return;
        }

        if (!s.act.empty()) {
            const ActResult r = hooks_.act ? hooks_.act(s, false)
                                           : ActResult{ false, "no act hook" };
            if (!r.ok) {
                // 动作失败本身就是设备异常：先按停止处理（发白名单收尾），再进 FatalStop。
                DoStop("动作失败: " + s.act + " " + r.why, true);
                SetPhase(Phase::FatalStop, "动作失败: " + s.act + " " + r.why);
                run_ = false;
                return;
            }
        }

        if (s.hasExpect) {
            const ExpectResult er = WaitChannel(s);
            if (er == ExpectResult::Stopped) {
                DoStop("用户停止", true);
                run_ = false;
                return;
            }
            if (er == ExpectResult::Timeout) {
                DoStop("等条件超时: " + s.channel, true);
                SetPhase(Phase::FatalStop, "等条件超时: " + s.channel);
                run_ = false;
                return;
            }
        }
    }

    SetPhase(Phase::Done, "");
    Log("AUTO done: " + def_.id);
    run_ = false;
}

jsonx::Value FlowRunner::State() const {
    jsonx::Value v = jsonx::Value::MakeObject();
    std::lock_guard<std::mutex> lk(mu_);
    v.set("phase", PhaseName(phase_));
    v.set("flowId", def_.id);
    v.set("title", def_.title);
    v.set("step", stepIndex_ + 1);
    v.set("stepCount", static_cast<int>(def_.steps.size()));
    v.set("stepName", stepName_);
    v.set("reason", reason_);
    const long long end = (phase_ == Phase::Done || phase_ == Phase::Stopped ||
                           phase_ == Phase::FatalStop)
                              ? (endedMs_ > 0 ? endedMs_ : NowMs())
                              : (startedMs_ > 0 ? NowMs() : 0);
    v.set("elapsedMs", startedMs_ > 0 ? (end - startedMs_) : 0);
    return v;
}

} // namespace autoflow
