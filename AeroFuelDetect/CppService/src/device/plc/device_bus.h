#pragma once
// ============================================================================
// 设备总线（DevBus）——本工程里 PLC / 串口 I/O 的唯一所有者
// ----------------------------------------------------------------------------
// 设计目标（现场返工后的定稿要求）：
//   1) 所有设备访问都必须经过这一条线程，任何人不得直接调 FuelDevice，
//      避免两个线程同时往同一串口写、PLC 回错帧。
//   2) 三条优先级队列：
//        Safety（最高）：急停、停止、回原点等安全动作，写完才算完；
//        Ops（普通）  ：界面点按钮、流程步骤下发的读写；
//        Poll（最低） ：后台周期轮询（读快照），队列空闲时才执行。
//   3) 设备忙就排队，不拒绝：请求压进对应优先级队列（每条约 256 格），
//      设备线程按优先级串行执行；只有队列满或 Stop 之后才拒收并 Warn。
//      界面的防连点靠 UiCommandRunner 的命令槽，不靠设备层拒收。
//      Busy() 只用来说明"现在在做什么"，不参与拒收判定。
//   4) 每个请求带 waitMs 超时（默认 2500ms），超时释放调用方，
//      但不打断已经在设备上执行的帧（执行中途打断会写出半帧）。
//
// 对外边界（2026-12-28 收敛）：
//   本类是 COM2 这条链对外的唯一门面。上层（CoreEngine / CommandRouter /
//   DetectFlow）只 include 这个头，拿到的也只有它和 plc_types.h 里的纯数据；
//   FuelDevice 这个类名在本头只做前置声明 —— 设备实例由本类自己 new，
//   生命周期也由本类管，外面既不能换、也不能绕过总线直接调。
//
// 数据流：UI/流程引擎 -> DevBus::Post -> 设备线程 -> FuelDevice::WriteRegisters 等
//       -> DevResult（含 PlcOpResult 与 DeviceSnapshot 快照）-> 调用方 Wait
// ============================================================================
// Device bus: the sole owner of PLC/serial I/O.
#include <atomic>
#include <condition_variable>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "../device_module.h"   // module::DeviceModule（Module() 的返回类型）
#include "plc_types.h"          // PlcOpResult / DeviceSnapshot（纯数据，见文件头）

namespace plc {

class FuelDevice;   // 设备实现（帧/动作表/仿真）：上层不 include、只经本类访问
class ActionMap;    // 动作表类型也只在实现里出现（上层拿引用即可）

// 请求类型：轮询（只读快照）/ 单次读 / 单次写 / 批量写 / 按动作名执行（推荐）/ AR 位置读。
enum class ReqKind { Poll = 0, Read = 1, Write = 2, Batch = 3, Action = 4, ArRead = 5 };
// 优先级：数值越小越优先。
//   Safety = P0 停止/安全动作（永不被取消）
//   Ops    = P1 写寄存器、批量写、动作（0096 / 0097 / 0098）
//   Poll   = P2 必须读（主 50 字轮询，单槽只留最新一条）
//   Diag   = P3 诊断读（B/G/D 块、A 区按需读，单槽只留最新一条，可丢）
enum class ReqPrio { Safety = 0, Ops = 1, Poll = 2, Diag = 3 };

// 一条设备请求。addr 是 DM 字地址（16 进制书写），value 单字写入值，
// words 用于批量写；Action 请求只用 action + words（参数），地址由设备模块自己查表。
struct DevRequest {
    ReqKind kind = ReqKind::Poll;
    ReqPrio prio = ReqPrio::Ops;
    unsigned int addr = 0;
    unsigned int value = 0;
    unsigned int count = 0;
    std::vector<unsigned int> words;
    std::string action;      // Kind=Action 时的动作名（OUT1_ON / SEND_POSITION ...）
    int waitMs = 2500;
    std::string tag;
    // 0 = 同步路径（有人 Wait）；非 0 = 结果写回 ResultTable 的这个槽，调用方不等。
    unsigned int token = 0;
};

// 一条请求的最终结果：
//   ok            整体是否成功
//   abandoned     调用方超时放弃（请求可能仍在设备上执行）
//   executionStarted 设备线程是否已真正开始执行（用于判断"能不能重发"）
//   plc           协议层结果（帧、结束码、中文说明）
//   snap          执行后顺手取的一份快照（写操作后界面要立刻刷新）
//   why           失败原因（中文，直接显示）
struct DevResult {
    bool ok = false;
    bool abandoned = false;
    bool executionStarted = false;
    PlcOpResult plc;
    DeviceSnapshot snap;
    std::string tag;
    std::string why;
};

// 一次调用的句柄：Post 之后拿它 Wait(timeoutMs)。
// TryBegin/Complete 由设备线程使用，保证一条请求只被执行一次（防止重复触发）。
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

// 设备总线主类：持有唯一的设备线程 + 三条队列（safety_ / ops_ / poll_），
// 并持有唯一的 FuelDevice 实例（Build 时创建，Stop 后不销毁，析构时才释放）。
class DevBus {
public:
    ~DevBus();          // 析构时才释放设备：Stop 之后仍允许上级遍历模块做收尾
    DevBus();
    DevBus(const DevBus&) = delete;
    DevBus& operator=(const DevBus&) = delete;

    // 创建待驱动的设备实例（进程内唯一）。必须在 LoadConfig/Open/Start 之前调用，
    // 之后不得再换实例 —— 换设备只改这一处，上层无感。
    bool Build(std::string& err);

    // 给 Engine 的模块注册表用（LoadConfig / Open / Start / Stop / ActionNames 都走它），
    // 也让 Engine 查重动作名。返回指针在 DevBus 存活期间有效。
    module::DeviceModule* Module() const;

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
    // 上层唯一该用的写入口：给动作名 + 参数，地址/值/帧由设备模块决定。
    DevResult Execute(const std::string& tag, const std::string& action,
                      const std::vector<unsigned int>& args,
                      ReqPrio prio = ReqPrio::Ops, int waitMs = 2500);
    // A 区当前位置（只读）。mode: once / start / stop；走 Diag（P3）优先级。
    DevResult ArRead(const std::string& tag, const std::string& mode, int waitMs = 3000);
    int CancelPending();
    bool Running() const { return running_.load(); }
    size_t Pending() const;

    // 设备忙的唯一权威：由设备线程在执行请求期间置位/复位，其他线程只读。
    // 轮询（Poll）不算忙，只有读写/批量写这类真正的设备操作才算。
    bool Busy() const { return busy_.load(); }
    std::string BusyInfo() const;       // "读寄存器 压力采集" 之类的可读描述

    // 设备属性：由总线对外回答，上层只问总线，不持有设备对象。
    // 还没 Build 时按仿真处理。
    bool Simulate() const;
    bool WriteEnabled() const;

    // 动作表（唯一一份，归设备模块持有）。上层查动作名/描述一律走这里，
    // 不许自己 new 一份 ActionMap。没 Build 时调用属于程序错误，会直接崩，不静默兜底。
    const ActionMap& Actions() const;

private:
    // 每条优先级队列的上限（格）；满了就拒收，请求方 Wait 收到 rejected，结果槽被 Abandon。
    static constexpr size_t kMaxQueuedRequests = 256;
    void Loop();
    std::shared_ptr<DevCall> Pop();
    void Push(std::shared_ptr<DevCall> c);

    std::unique_ptr<FuelDevice> dev_;   // 本类独占：创建、驱动、释放都在这里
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
    std::shared_ptr<DevCall> poll_;   // P2 必须读：单槽，新请求取代旧的
    std::shared_ptr<DevCall> diag_;   // P3 诊断读：单槽，新请求取代旧的
};

} // namespace plc
