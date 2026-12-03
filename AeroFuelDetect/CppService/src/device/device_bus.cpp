#include "device/device_bus.h"

#include <chrono>

namespace device {

// ---------------------------------------------------------------- DevCall

std::shared_ptr<DevResult> DevCall::Wait(int timeoutMs) {
    std::unique_lock<std::mutex> lk(mu_);
    const bool signalled = cv_.wait_for(lk, std::chrono::milliseconds(timeoutMs),
                                        [this] { return done_ || abandoned_; });
    if (signalled && res_) {
        return res_;
    }
    // 超时或已被取消：把请求标记作废，执行线程回头看到就不会再发。
    abandoned_ = true;
    auto r = std::make_shared<DevResult>();
    r->ok = false;
    r->abandoned = true;
    r->tag = req_.tag;
    r->why = "timeout";
    return r;
}

void DevCall::Complete(std::shared_ptr<DevResult> r) {
    std::lock_guard<std::mutex> lk(mu_);
    if (abandoned_) return;      // 调用方已经不等了
    res_ = std::move(r);
    done_ = true;
    cv_.notify_all();
}

bool DevCall::Abandon(const std::string& why) {
    std::lock_guard<std::mutex> lk(mu_);
    if (done_) return false;     // 已经执行完，取消失败
    if (abandoned_) return false;
    abandoned_ = true;
    auto r = std::make_shared<DevResult>();
    r->ok = false;
    r->abandoned = true;
    r->tag = req_.tag;
    r->why = why;
    res_ = std::move(r);
    cv_.notify_all();
    return true;
}

bool DevCall::Done() const {
    std::lock_guard<std::mutex> lk(mu_);
    return done_;
}

// ---------------------------------------------------------------- DevBus

bool DevBus::Start(std::string& err) {
    if (running_.load()) return true;
    if (!dev_) {
        err = "device bus: no FuelDevice attached";
        return false;
    }
    running_ = true;
    th_ = std::thread(&DevBus::Loop, this);
    return true;
}

void DevBus::Stop() {
    if (!running_.exchange(false)) {
        if (th_.joinable() && std::this_thread::get_id() != th_.get_id()) th_.join();
        return;
    }
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (auto& c : safety_) c->Abandon("stopped");
        for (auto& c : ops_) c->Abandon("stopped");
        if (poll_) poll_->Abandon("stopped");
        safety_.clear();
        ops_.clear();
        poll_.reset();
    }
    cvReady_.notify_all();
    if (th_.joinable() && std::this_thread::get_id() != th_.get_id()) th_.join();
}

void DevBus::Push(std::shared_ptr<DevCall> c) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        const ReqPrio p = c->Request().prio;
        if (p == ReqPrio::Safety) {
            safety_.push_back(c);
        } else if (p == ReqPrio::Poll) {
            // 采集读只留最新一帧：旧的直接作废，不堆积。
            if (poll_) poll_->Abandon("superseded");
            poll_ = c;
        } else {
            ops_.push_back(c);
        }
    }
    cvReady_.notify_one();
}

std::shared_ptr<DevCall> DevBus::Pop() {
    std::unique_lock<std::mutex> lk(mu_);
    if (safety_.empty() && ops_.empty() && !poll_) {
        cvReady_.wait_for(lk, std::chrono::milliseconds(50));
    }
    if (!safety_.empty()) {
        auto c = safety_.front();
        safety_.pop_front();
        return c;
    }
    if (!ops_.empty()) {
        auto c = ops_.front();
        ops_.pop_front();
        return c;
    }
    if (poll_) {
        auto c = poll_;
        poll_.reset();
        return c;
    }
    return nullptr;
}

void DevBus::Loop() {
    while (running_.load()) {
        auto call = Pop();
        if (!call) continue;

        const DevRequest& r = call->Request();
        auto res = std::make_shared<DevResult>();
        res->tag = r.tag;

        if (!dev_) {
            res->why = "no device";
            call->Complete(res);
            continue;
        }

        switch (r.kind) {
        case ReqKind::Poll:
            res->ok = dev_->Poll(res->snap);
            res->why = res->snap.plcMessage;
            break;
        case ReqKind::Read:
            res->plc = dev_->ReadRegisters(r.addr, r.count);
            res->ok = res->plc.ok;
            res->why = res->plc.message;
            break;
        case ReqKind::Write:
            res->plc = dev_->WriteRegister(r.addr, r.value);
            res->ok = res->plc.ok;
            res->why = res->plc.message;
            break;
        case ReqKind::Batch:
            res->plc = dev_->WriteRegisters(r.addr, r.words);
            res->ok = res->plc.ok;
            res->why = res->plc.message;
            break;
        }
        call->Complete(res);
    }
}

std::shared_ptr<DevCall> DevBus::Post(const DevRequest& r) {
    auto c = std::make_shared<DevCall>(r);
    Push(c);
    return c;
}

DevResult DevBus::Submit(const DevRequest& r) {
    if (!running_.load()) {
        DevResult d;
        d.tag = r.tag;
        d.why = "device bus not running";
        return d;
    }
    auto c = Post(r);
    auto res = c->Wait(r.waitMs);
    return res ? *res : DevResult{};
}

DevResult DevBus::Write(const std::string& tag, unsigned int addr, unsigned int value,
                        ReqPrio prio, int waitMs) {
    DevRequest r;
    r.kind = ReqKind::Write;
    r.prio = prio;
    r.addr = addr;
    r.value = value;
    r.tag = tag;
    r.waitMs = waitMs;
    return Submit(r);
}

DevResult DevBus::WriteBatch(const std::string& tag, unsigned int addr,
                             const std::vector<unsigned int>& words,
                             ReqPrio prio, int waitMs) {
    DevRequest r;
    r.kind = ReqKind::Batch;
    r.prio = prio;
    r.addr = addr;
    r.words = words;
    r.tag = tag;
    r.waitMs = waitMs;
    return Submit(r);
}

DevResult DevBus::Read(const std::string& tag, unsigned int addr, unsigned int count,
                       int waitMs) {
    DevRequest r;
    r.kind = ReqKind::Read;
    r.prio = ReqPrio::Ops;
    r.addr = addr;
    r.count = count;
    r.tag = tag;
    r.waitMs = waitMs;
    return Submit(r);
}

int DevBus::CancelPending() {
    std::deque<std::shared_ptr<DevCall>> dropped;
    {
        std::lock_guard<std::mutex> lk(mu_);
        dropped.swap(ops_);
        if (poll_) {
            dropped.push_back(poll_);
            poll_.reset();
        }
    }
    int n = 0;
    for (auto& c : dropped) {
        if (c->Abandon("aborted by stop")) ++n;
    }
    return n;
}

size_t DevBus::Pending() const {
    std::lock_guard<std::mutex> lk(mu_);
    return safety_.size() + ops_.size() + (poll_ ? 1u : 0u);
}

} // namespace device
