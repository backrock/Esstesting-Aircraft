#pragma once
// =============================================================================
// 结果槽表（固定 64 个槽，方案 2）
// ----------------------------------------------------------------------------
// 一个已提交的任务对应一个槽。提交时分配、结果写入后置 Filled、等待方取走时
// 拷出并清空并把槽收回（gen+1）。
//
// 约定（改之前务必读）：
//   1) 槽不是队列：槽与槽之间没有任何共享结构，不需要整表锁；表锁 allocMu_
//      只在分配/回收那一瞬持有。
//   2) 每个槽一把 mu，仅在"写入拷贝"和"取走清空"时使用；等待方的轮询只读
//      ver（atomic，acquire），不加锁。
//   3) token = (gen << 8) | index。gen 是代数：槽被复用后旧 token 的 gen 对不上，
//      迟到的写入和重复的读取都会被拒掉，不会串结果。
//   4) 没有条件变量、没有通知：写者只发布 Filled，等待方自己 20 ms 轮询。
// =============================================================================
#include <atomic>
#include <mutex>
#include <string>

class ResultTable {
public:
    static constexpr int kSlots = 64;
    static constexpr int kMaxPayload = 160;

    static ResultTable& Instance();

    // 申请一个空槽；返回 token，0 表示没有空槽。
    unsigned int Alloc();

    // 提交阶段失败（入队被拒、参数非法）时归还。
    void Free(unsigned int token);

    // 执行方写结果。token 失效（已取消/已被回收）时返回 false，调用方只记日志。
    bool Complete(unsigned int token, bool ok, int code, const std::string& why,
                  const std::string& tx, const std::string& rx, const std::string& endCode);

    // 等待方取结果：0 = 取到（outJson 有效），1 = 还没好，2 = 失效（已取消/过期）。
    int Take(unsigned int token, std::string& outJson);

    // 等待方放弃（超时/取消）。之后该 token 的迟到写入一律被拒。
    void Abandon(unsigned int token, const std::string& why);

    // 是否仍是"已提交、等待结果"的状态。
    bool Pending(unsigned int token) const;

    // 引擎启动/停止时整体复位。
    void Reset();

private:
    enum State { Idle = 0, Reserved = 1, Filled = 2 };

    struct Slot {
        std::mutex mu;
        std::atomic<unsigned int> ver{0};   // (gen << 8) | state
        bool ok = false;
        int code = 0;
        std::string why;
        std::string tx;
        std::string rx;
        std::string endCode;
    };

    ResultTable() = default;
    static unsigned int TokenOf(int index, unsigned int gen) { return (gen << 8) | static_cast<unsigned int>(index); }

    Slot slots_[kSlots];
    std::mutex allocMu_;
};
