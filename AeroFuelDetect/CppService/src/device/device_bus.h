#pragma once
// Device bus: the sole owner of PLC/serial I/O.
#include <atomic>
#include <condition_variable>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "device/fuel_device.h"

namespace device {

enum class ReqKind { Poll = 0, Read = 1, Write = 2, Batch = 3 };
enum class ReqPrio { Safety = 0, Ops = 1, Poll = 2 };

struct DevRequest {
    ReqKind kind = ReqKind::Poll;
    ReqPrio prio = ReqPrio::Ops;
    unsigned int addr = 0;
    unsigned int value = 0;
    unsigned int count = 0;
    std::vector<unsigned int> words;
    int waitMs = 2500;
    std::string tag;
};

struct DevResult {
    bool ok = false;
    bool abandoned = false;
    bool executionStarted = false;
    PlcOpResult plc;
    DeviceSnapshot snap;
    std::string tag;
    std::string why;
};

class DevCall {
public:
    explicit DevCall(DevRequest r) : req_(std::move(r)) {}
    const DevRequest& Request() const { return req_; }
    std::shared_ptr<DevResult> Wait(int timeoutMs);
    void Complete(std::shared_ptr<DevResult> r);
    bool Abandon(const std::string& why);
    bool TryBegin();
    bool Done() const;

private:
    DevRequest req_;
    mutable std::mutex mu_;
    std::condition_variable cv_;
    bool done_ = false;
    bool abandoned_ = false;
    bool started_ = false;
    std::shared_ptr<DevResult> res_;
};

class DevBus {
public:
    ~DevBus() { Stop(); }
    DevBus() = default;
    DevBus(const DevBus&) = delete;
    DevBus& operator=(const DevBus&) = delete;

    void Attach(FuelDevice* dev) { dev_ = dev; }
    bool Start(std::string& err);
    void Stop();
    std::shared_ptr<DevCall> Post(const DevRequest& r);
    DevResult Submit(const DevRequest& r);
    DevResult Write(const std::string& tag, unsigned int addr, unsigned int value,
                    ReqPrio prio = ReqPrio::Ops, int waitMs = 2500);
    DevResult WriteBatch(const std::string& tag, unsigned int addr,
                         const std::vector<unsigned int>& words,
                         ReqPrio prio = ReqPrio::Ops, int waitMs = 2500);
    DevResult Read(const std::string& tag, unsigned int addr, unsigned int count,
                   int waitMs = 2500);
    int CancelPending();
    bool Running() const { return running_.load(); }
    size_t Pending() const;

    // 设备忙的唯一权威：由设备线程在执行请求期间置位/复位，其他线程只读。
    // 轮询（Poll）不算忙，只有读写/批量写这类真正的设备操作才算。
    bool Busy() const { return busy_.load(); }
    std::string BusyInfo() const;       // "读寄存器 压力采集" 之类的可读描述

private:
    static constexpr size_t kMaxQueuedRequests = 256;
    void Loop();
    std::shared_ptr<DevCall> Pop();
    void Push(std::shared_ptr<DevCall> c);

    FuelDevice* dev_ = nullptr;
    std::thread th_;
    std::atomic<bool> running_{false};
    std::atomic<bool> busy_{false};
    mutable std::mutex infoMu_;
    std::string busyKind_;
    std::string busyTag_;
    mutable std::mutex mu_;
    std::condition_variable cvReady_;
    std::deque<std::shared_ptr<DevCall>> safety_;
    std::deque<std::shared_ptr<DevCall>> ops_;
    std::shared_ptr<DevCall> poll_;
};

} // namespace device
