// =============================================================================
// 设备总线实现。核心是三段：
//   Push（按优先级入队，轮询只保留最新一条）
//   Pop（优先级调度：先 safety_，再 ops_，最后 poll_）
//   Loop（真正调 FuelDevice 执行，并在执行期间置 Busy 标志）
//
// 超时语义（DevCall::Wait）：
//   排队阶段超时 -> 可以把请求撤掉，判"未执行"；
//   已在设备上执行 -> 不能撤回（串口帧已经发出去了），只能判"结果未知"，
//   由上层决定是否重发。这一点直接关系到"一条指令只写一次"，务必保持。
// =============================================================================
#include "device_bus.h"
#include "fuel_device.h"      // 设备实现（帧/动作表/仿真）：只在本 .cpp 里出现，头文件里只前置声明
#include "business/result_table.h"
#include <chrono>

namespace plc {

DevBus::DevBus() = default;

// 析构时才释放设备实例。Stop() 故意不 reset：Engine 停机顺序里"停总线线程"之后
// 还要遍历模块做 Stop()（plc 那个模块就是这个实例），提前释放会拿到悬空指针。
DevBus::~DevBus() {
    Stop();
    dev_.reset();
}

// 建唯一设备实例。上层只知道"总线里有个设备"，不知道它是 FuelDevice。
bool DevBus::Build(std::string& err) {
    if (dev_) return true;
    dev_.reset(new FuelDevice());
    if (!dev_) { err = "device bus: 设备实例创建失败"; return false; }
    return true;
}

// 模块注册表要的那一份：LoadConfig/Open/Start/Stop/ActionNames 都作用在这个实例上。
module::DeviceModule* DevBus::Module() const {
    return dev_.get();
}

bool DevBus::WriteEnabled() const { return dev_ ? dev_->WriteEnabled() : false; }

const ActionMap& DevBus::Actions() const { return dev_->Actions(); }

// 等结果。超时后：未开始的请求标记为"已取消"，已开始的标记为"结果未知"。
// 两种超时都不会杀掉设备线程，设备线程会继续把当前这一帧做完。
std::shared_ptr<DevResult> DevCall::Wait(int timeoutMs) {
    std::unique_lock<std::mutex> lk(mu_);
    if (cv_.wait_for(lk, std::chrono::milliseconds(timeoutMs), [this] { return done_ || abandoned_; }) && res_)
        return res_;

    // A queued request can be cancelled. Once I/O has started, cancellation cannot
    // retract a serial frame; report the outcome as unknown rather than "not sent".
    auto r = std::make_shared<DevResult>();
    r->ok = false;
    r->abandoned = true;
    r->executionStarted = started_;
    r->tag = req_.tag;
    r->why = started_ ? "timeout; device execution outcome unknown" : "timeout; queued request cancelled";
    abandoned_ = true;
    res_ = r;
    cv_.notify_all();
    return r;
}

void DevCall::Complete(std::shared_ptr<DevResult> r) {
    std::lock_guard<std::mutex> lk(mu_);
    if (abandoned_) return;
    r->executionStarted = started_;
    res_ = std::move(r);
    done_ = true;
    cv_.notify_all();
}

bool DevCall::Abandon(const std::string& why) {
    std::lock_guard<std::mutex> lk(mu_);
    if (done_ || abandoned_ || started_) return false;
    abandoned_ = true;
    res_ = std::make_shared<DevResult>();
    res_->abandoned = true;
    res_->tag = req_.tag;
    res_->why = why;
    cv_.notify_all();
    return true;
}

bool DevCall::TryBegin() {
    std::lock_guard<std::mutex> lk(mu_);
    if (done_ || abandoned_) return false;
    started_ = true;
    return true;
}

bool DevCall::Done() const {
    std::lock_guard<std::mutex> lk(mu_);
    return done_;
}

bool DevBus::Start(std::string& err) {
    if (running_.load()) return true;
    if (!dev_) { err = "device bus: 设备还没建（先调 Build）"; return false; }
    running_ = true;
    th_ = std::thread(&DevBus::Loop, this);
    return true;
}

void DevBus::Stop() {
    running_.store(false);
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (auto& c : safety_) { c->Abandon("stopped before execution"); if (c->Request().token) ResultTable::Instance().Abandon(c->Request().token, "bus stopped"); }
        for (auto& c : ops_) { c->Abandon("stopped before execution"); if (c->Request().token) ResultTable::Instance().Abandon(c->Request().token, "bus stopped"); }
        if (poll_) { poll_->Abandon("stopped before execution"); if (poll_->Request().token) ResultTable::Instance().Abandon(poll_->Request().token, "bus stopped"); }
        if (diag_) { diag_->Abandon("stopped before execution"); if (diag_->Request().token) ResultTable::Instance().Abandon(diag_->Request().token, "bus stopped"); }
        safety_.clear(); ops_.clear(); poll_.reset(); diag_.reset();
    }
    cvReady_.notify_all();
    if (th_.joinable() && std::this_thread::get_id() != th_.get_id()) th_.join();
}

// 入队：Poll 位只保留最新一条（旧的那条直接判"被取代"，不执行），
// Safety/Ops 走队列，超过 256 条直接拒绝（防止界面连点把内存打满）。
void DevBus::Push(std::shared_ptr<DevCall> c) {
    bool rejected = false;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (!running_.load()) {
            rejected = true;
        } else {
            const ReqPrio p = c->Request().prio;
            if (p == ReqPrio::Poll) {
                if (poll_) poll_->Abandon("superseded by newer poll");
                poll_ = c;
            } else if (p == ReqPrio::Diag) {
                // P3 诊断读/按需读同样只留最新一条，旧的直接丢（它只是"看一眼"，不是必须）。
                if (diag_) diag_->Abandon("superseded by newer diag read");
                diag_ = c;
            } else if (p == ReqPrio::Safety) {
                if (safety_.size() >= kMaxQueuedRequests) rejected = true;
                else safety_.push_back(c);
            } else {
                if (ops_.size() >= kMaxQueuedRequests) rejected = true;
                else ops_.push_back(c);
            }
        }
    }
    if (rejected) {
        c->Abandon("device request queue full or bus stopped");
        if (c->Request().token) ResultTable::Instance().Abandon(c->Request().token, "device request queue full or bus stopped");
    } else cvReady_.notify_one();
}

std::shared_ptr<DevCall> DevBus::Pop() {
    std::unique_lock<std::mutex> lk(mu_);
    cvReady_.wait(lk, [this] {
        return !running_.load() || !safety_.empty() || !ops_.empty() || poll_ || diag_;
    });
    if (!safety_.empty()) { auto c = safety_.front(); safety_.pop_front(); return c; }   // P0
    if (!ops_.empty()) { auto c = ops_.front(); ops_.pop_front(); return c; }           // P1
    if (poll_) { auto c = poll_; poll_.reset(); return c; }                             // P2
    if (diag_) { auto c = diag_; diag_.reset(); return c; }                             // P3
    return nullptr;
}

// 设备线程主体。重点：
//   1) 优先级顺序固定：安全动作(P0) -> 业务读写(P1) -> 必须读(P2) -> 诊断读(P3)；
//   2) 只有非轮询请求才置 busy_，界面据此显示"设备忙：写寄存器 xxx"；
//   3) 每一步都调 call->Complete 释放调用方，绝不吞异常结果。
void DevBus::Loop() {
    while (running_.load()) {
        auto call = Pop();
        if (!call) continue;
        if (!call->TryBegin()) continue; // timed-out/cancelled while still queued
        const DevRequest& r = call->Request();
        auto res = std::make_shared<DevResult>();
        res->tag = r.tag;
        if (!dev_) {
            res->why = "no device";
            if (r.token) ResultTable::Instance().Complete(r.token, false, 7, "no device", "", "", "");
            call->Complete(res);
            continue;
        }
        if (r.kind != ReqKind::Poll) {
            std::lock_guard<std::mutex> lk(infoMu_);
            busyKind_ = r.kind == ReqKind::Read   ? "读寄存器"
                      : r.kind == ReqKind::Write  ? "写寄存器"
                      : r.kind == ReqKind::Batch  ? "批量写"
                      : r.kind == ReqKind::ArRead ? "读当前位置" : "执行动作";
            busyTag_ = r.tag;
            busy_ = true;
        }
        switch (r.kind) {
        case ReqKind::Poll:
            res->ok = dev_->Poll(res->snap);
            res->why = res->snap.plcMessage;
            break;
        case ReqKind::Read:
            res->plc = dev_->ReadRegisters(r.addr, r.count);
            res->ok = res->plc.ok; res->why = res->plc.message;
            break;
        case ReqKind::Write:
            res->plc = dev_->WriteRegister(r.addr, r.value);
            res->ok = res->plc.ok; res->why = res->plc.message;
            break;
        case ReqKind::Batch:
            res->plc = dev_->WriteRegisters(r.addr, r.words);
            res->ok = res->plc.ok; res->why = res->plc.message;
            break;
        case ReqKind::Action:
            res->plc = dev_->Execute(r.action, r.words);
            res->ok = res->plc.ok; res->why = res->plc.message;
            break;
        case ReqKind::ArRead:
            res->plc = dev_->ArReadCommand(r.action);
            res->ok = res->plc.ok; res->why = res->plc.message;
            break;
        }
        if (r.kind != ReqKind::Poll) {
            std::lock_guard<std::mutex> lk(infoMu_);
            busy_ = false;
            busyKind_.clear();
            busyTag_.clear();
        }
        // 提交路径（token != 0）：结果写进槽，调用方自己轮询取；这里只写一次。
        if (r.token) {
            ResultTable::Instance().Complete(r.token, res->ok, res->ok ? 0 : 4,
                                             res->why, res->plc.tx, res->plc.rx, res->plc.endCode);
        }
        call->Complete(res);
    }
}

std::string DevBus::BusyInfo() const {
    std::lock_guard<std::mutex> lk(infoMu_);
    if (!busy_.load()) return "";
    if (busyTag_.empty()) return busyKind_;
    return busyKind_ + "：" + busyTag_;
}

// 仿真标志在 LoadConfig 时一次定死、之后只读，所以这里直接读设备、不加锁。
// 还没 Attach 设备时按仿真处理（跟原来 CommandRouter 的兜底一致）。
bool DevBus::Simulate() const { return dev_ ? dev_->Simulate() : true; }

std::shared_ptr<DevCall> DevBus::Post(const DevRequest& r) {
    auto c = std::make_shared<DevCall>(r);
    Push(c);
    return c;
}

DevResult DevBus::Submit(const DevRequest& r) {
    if (!running_.load()) { DevResult d; d.tag = r.tag; d.why = "device bus not running"; return d; }
    auto res = Post(r)->Wait(r.waitMs);
    return res ? *res : DevResult{};
}

DevResult DevBus::Write(const std::string& tag, unsigned int addr, unsigned int value, ReqPrio prio, int waitMs) {
    DevRequest r; r.kind = ReqKind::Write; r.prio = prio; r.addr = addr; r.value = value; r.tag = tag; r.waitMs = waitMs;
    return Submit(r);
}

DevResult DevBus::WriteBatch(const std::string& tag, unsigned int addr,
                             const std::vector<unsigned int>& words, ReqPrio prio, int waitMs) {
    DevRequest r; r.kind = ReqKind::Batch; r.prio = prio; r.addr = addr; r.words = words; r.tag = tag; r.waitMs = waitMs;
    return Submit(r);
}

DevResult DevBus::Read(const std::string& tag, unsigned int addr, unsigned int count, int waitMs) {
    DevRequest r; r.kind = ReqKind::Read; r.prio = ReqPrio::Ops; r.addr = addr; r.count = count; r.tag = tag; r.waitMs = waitMs;
    return Submit(r);
}

DevResult DevBus::Execute(const std::string& tag, const std::string& action,
                          const std::vector<unsigned int>& args, ReqPrio prio, int waitMs) {
    DevRequest r; r.kind = ReqKind::Action; r.prio = prio; r.action = action; r.words = args; r.tag = tag; r.waitMs = waitMs;
    return Submit(r);
}

// A 区当前位置：mode = once / start / stop。
// 只读、可丢，所以固定走 P3（Diag）；即使被更新的一条取代也不会影响流程。
DevResult DevBus::ArRead(const std::string& tag, const std::string& mode, int waitMs) {
    DevRequest r;
    r.kind = ReqKind::ArRead;
    r.prio = ReqPrio::Diag;
    r.action = mode;
    r.tag = tag;
    r.waitMs = waitMs;
    return Submit(r);
}

// 取消所有尚未开始执行的普通请求、轮询与诊断读（安全动作 P0 不取消）。
// 流程引擎"停止"时用它，避免停止后队列里的旧步骤还在继续下发。
int DevBus::CancelPending() {
    std::deque<std::shared_ptr<DevCall>> dropped;
    {
        std::lock_guard<std::mutex> lk(mu_);
        dropped.swap(ops_);
        if (poll_) { dropped.push_back(poll_); poll_.reset(); }
        if (diag_) { dropped.push_back(diag_); diag_.reset(); }
    }
    int n = 0;
    for (auto& c : dropped) {
        if (c->Abandon("aborted before execution")) ++n;
        if (c->Request().token) ResultTable::Instance().Abandon(c->Request().token, "aborted before execution");
    }
    return n;
}

size_t DevBus::Pending() const {
    std::lock_guard<std::mutex> lk(mu_);
    return safety_.size() + ops_.size() + (poll_ ? 1u : 0u) + (diag_ ? 1u : 0u);
}

} // namespace plc
