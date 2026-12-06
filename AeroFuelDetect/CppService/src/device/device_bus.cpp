#include "device/device_bus.h"
#include <chrono>

namespace device {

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
    if (!dev_) { err = "device bus: no FuelDevice attached"; return false; }
    running_ = true;
    th_ = std::thread(&DevBus::Loop, this);
    return true;
}

void DevBus::Stop() {
    running_.store(false);
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (auto& c : safety_) c->Abandon("stopped before execution");
        for (auto& c : ops_) c->Abandon("stopped before execution");
        if (poll_) poll_->Abandon("stopped before execution");
        safety_.clear(); ops_.clear(); poll_.reset();
    }
    cvReady_.notify_all();
    if (th_.joinable() && std::this_thread::get_id() != th_.get_id()) th_.join();
}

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
            } else if (p == ReqPrio::Safety) {
                if (safety_.size() >= kMaxQueuedRequests) rejected = true;
                else safety_.push_back(c);
            } else {
                if (ops_.size() >= kMaxQueuedRequests) rejected = true;
                else ops_.push_back(c);
            }
        }
    }
    if (rejected) c->Abandon("device request queue full or bus stopped");
    else cvReady_.notify_one();
}

std::shared_ptr<DevCall> DevBus::Pop() {
    std::unique_lock<std::mutex> lk(mu_);
    cvReady_.wait(lk, [this] { return !running_.load() || !safety_.empty() || !ops_.empty() || poll_; });
    if (!safety_.empty()) { auto c = safety_.front(); safety_.pop_front(); return c; }
    if (!ops_.empty()) { auto c = ops_.front(); ops_.pop_front(); return c; }
    if (poll_) { auto c = poll_; poll_.reset(); return c; }
    return nullptr;
}

void DevBus::Loop() {
    while (running_.load()) {
        auto call = Pop();
        if (!call) continue;
        if (!call->TryBegin()) continue; // timed-out/cancelled while still queued
        const DevRequest& r = call->Request();
        auto res = std::make_shared<DevResult>();
        res->tag = r.tag;
        if (!dev_) { res->why = "no device"; call->Complete(res); continue; }
        if (r.kind != ReqKind::Poll) {
            std::lock_guard<std::mutex> lk(infoMu_);
            busyKind_ = r.kind == ReqKind::Read ? "读寄存器"
                      : r.kind == ReqKind::Write ? "写寄存器" : "批量写";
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
        }
        if (r.kind != ReqKind::Poll) {
            std::lock_guard<std::mutex> lk(infoMu_);
            busy_ = false;
            busyKind_.clear();
            busyTag_.clear();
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

int DevBus::CancelPending() {
    std::deque<std::shared_ptr<DevCall>> dropped;
    {
        std::lock_guard<std::mutex> lk(mu_);
        dropped.swap(ops_);
        if (poll_) { dropped.push_back(poll_); poll_.reset(); }
    }
    int n = 0;
    for (auto& c : dropped) if (c->Abandon("aborted before execution")) ++n;
    return n;
}

size_t DevBus::Pending() const {
    std::lock_guard<std::mutex> lk(mu_);
    return safety_.size() + ops_.size() + (poll_ ? 1u : 0u);
}

} // namespace device
