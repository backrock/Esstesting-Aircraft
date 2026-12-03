#pragma once
// 设备线程（DevBus）：串口句柄的唯一所有者。
//
// 规则（写代码前先看这一条）：
//   - 任何线程都不许直接调 FuelDevice 的读写函数；
//   - 想发动作就 Post 一个请求，由本线程在队首取出、串行执行、回填结果；
//   - 三档优先级：SAFETY（收尾）> OPS（auto / 手动写）> POLL（采集读，允许丢旧帧）。
//
// 这样就不需要跨模块共享锁，也不存在"在锁里做 I/O"的路径。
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
    int waitMs = 2500;      // 调用方最多等这么久；超时即作废（不是取消在途帧）
    std::string tag;        // 日志用：动作名 / "poll" / "manual"
};

struct DevResult {
    bool ok = false;
    bool abandoned = false;     // 调用方已放弃：超时或被清队列
    PlcOpResult plc;            // 写/读的帧与结果
    DeviceSnapshot snap;        // Poll 时有效
    std::string tag;
    std::string why;            // 失败原因：timeout / aborted / not running / 设备返回
};

// 一次请求的完成通知。用"结果槽 + 条件变量"，不用 std::future：
// future 析构会阻塞，停机时容易卡住。
class DevCall {
public:
    explicit DevCall(DevRequest r) : req_(std::move(r)) {}

    const DevRequest& Request() const { return req_; }

    // 调用方等待；超时返回 abandoned=true 的结果，并把请求标记为作废。
    std::shared_ptr<DevResult> Wait(int timeoutMs);

    // 执行线程回填；如果调用方已放弃，则丢弃。
    void Complete(std::shared_ptr<DevResult> r);

    // 取消（还没执行到的请求）。true = 成功作废。
    bool Abandon(const std::string& why);

    bool Done() const;

private:
    DevRequest req_;
    mutable std::mutex mu_;
    std::condition_variable cv_;
    bool done_ = false;
    bool abandoned_ = false;
    std::shared_ptr<DevResult> res_;
};

class DevBus {
public:
    void Attach(FuelDevice* dev) { dev_ = dev; }

    bool Start(std::string& err);
    void Stop();                            // 清队列 + join（可能等在途帧，最多约 2.4 s）

    std::shared_ptr<DevCall> Post(const DevRequest& r);
    DevResult Submit(const DevRequest& r);  // 投递并等待

    DevResult Write(const std::string& tag, unsigned int addr, unsigned int value,
                    ReqPrio prio = ReqPrio::Ops, int waitMs = 2500);
    DevResult WriteBatch(const std::string& tag, unsigned int addr,
                         const std::vector<unsigned int>& words,
                         ReqPrio prio = ReqPrio::Ops, int waitMs = 2500);
    DevResult Read(const std::string& tag, unsigned int addr, unsigned int count,
                   int waitMs = 2500);

    // 丢掉所有 OPS / POLL 待办（SAFETY 保留），让投递方立刻拿到 aborted。
    // 停止流程里的第一条命令，防止"停了还在发老动作"。
    int CancelPending();

    bool Running() const { return running_.load(); }
    size_t Pending() const;

private:
    void Loop();
    std::shared_ptr<DevCall> Pop();
    void Push(std::shared_ptr<DevCall> c);

    FuelDevice* dev_ = nullptr;
    std::thread th_;
    std::atomic<bool> running_{false};

    mutable std::mutex mu_;
    std::condition_variable cvReady_;
    std::deque<std::shared_ptr<DevCall>> safety_;
    std::deque<std::shared_ptr<DevCall>> ops_;
    std::shared_ptr<DevCall> poll_;     // 只保留最新一帧，旧的直接作废
};

} // namespace device
