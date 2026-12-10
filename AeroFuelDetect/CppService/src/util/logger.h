#pragma once
// ============================================================================
// 线程安全文件日志
// ----------------------------------------------------------------------------
// 三路日志各自一个文件（都在 <bin>\Engine\logs 下）：
//   EngineLog   : 引擎总日志（启动、流程、错误）
//   SerialLog   : PLC / 串口收发（含 TX/RX 原始帧，排查现场问题主要看它）
//   ModbusLog   : 以太网采集模块（在线/离线/换算）
// 同时保留最近若干行的内存环形缓冲，界面"系统日志"面板打开时先用它铺底，
// 不用从文件尾部再读一遍。
//
// 约定：地址、寄存器、指令字一律 16 进制书写（"D0014"、"006E"），
// 不要按 10 进制打印，现场对不上号。
// ============================================================================
// Thread-safe file logger. Also keeps an in-memory ring for recent lines so the
// UI "system log" panel can be primed after a reconnect.
//
// 2026-12-06（二次改造）：文件句柄一次打开、常驻不关，日志行直接写进去，
// 不再在内存里排队：
//   - 调用方（采集线程 / 设备线程 / UI 线程）持锁 fputs 一行，立刻离开；
//   - 只有 CRT 自带的几 KB 缓冲，不在进程里堆队列，磁盘慢也不会吃内存；
//   - WARN / ERROR 立刻 fflush；其余最多 1 秒或 64 KB 由后台线程刷一次；
//   - 日志跨天或超过体积上限时自动换下一份文件；
//   - Shutdown()/Flush() 会把未刷的内容写完（程序退出前必须调）。
#include <string>
#include <mutex>
#include <vector>
#include <thread>
#include <condition_variable>
#include <cstdio>

namespace util {

// Converts a raw byte stream into a printable form: "<HEX>" plus an ASCII view.
// Example: 40 30 30 52 ... | @ 0 0 R ...
std::string frameToText(const std::string& bytes);

class Logger {
public:
    Logger() = default;

    static Logger& Instance();

    // 2026-12-08：模块日志。串口/总线各写自己的文件，同时通过 SetMirror
    // 汇总到 Instance()，所以 UI 的"系统运行日志"面板照旧能看到全部行。
    static Logger& SerialLog();
    static Logger& ModbusLog();

    // 每写一行，再把同样的行投递给 mirror（不递归它的 mirror）。
    void SetMirror(Logger* mirror) { mirror_ = mirror; }

    // dir: target directory; filePrefix: e.g. "service". Creates the directory.
    // Opens the log file and starts the flusher thread.
    void Init(const std::string& dir, const std::string& filePrefix, bool consoleEcho = true);
    // Flushes what is buffered, closes the file, stops the flusher thread.
    void Shutdown();
    // Force everything written so far to hit the disk before returning.
    void Flush();

    void Info(const std::string& msg);
    void Warn(const std::string& msg);
    void Error(const std::string& msg);
    void Debug(const std::string& msg);

    // Frame-level trace: writes TX/RX with hex dump. Enabled by config trace_frames.
    void Trace(const std::string& msg);

    void SetTraceFrames(bool on) { traceFrames_ = on; }
    bool TraceFrames() const { return traceFrames_; }

    // Size cap per file: a long run would otherwise grow core_YYYYMMDD.log forever.
    // When the cap is hit the logger continues in core_YYYYMMDD_2.log, _3.log ...
    void SetMaxBytes(long long bytes) { maxBytes_ = bytes > 0 ? bytes : 0; }

    // Recent lines (already formatted, no timestamp) for UI priming.
    std::vector<std::string> RecentLines(size_t maxCount) const;

private:
    ~Logger();
    void Write(const char* level, const std::string& msg);
    // 被 mirror 调用：只落盘/进 recent，不再转发，避免环路。
    void WriteMirrored(const char* level, const std::string& msg);
    void Emit(const char* level, const std::string& msg, bool echo, bool allowMirror);

    // ---- 以下只在持锁时调用 ----
    void RollIfNeeded();                       // open / reopen per day or size cap

    // ---- 后台刷盘线程 ----
    void FlusherLoop();

    mutable std::mutex mu_;                    // 保护文件句柄、计数、recent_
    std::condition_variable cv_;               // 唤醒刷盘线程 / 退出
    std::thread flusher_;
    bool started_ = false;
    bool stopping_ = false;
    bool dirty_ = false;

    // 文件状态：只有持锁的调用方碰。
    FILE* fp_ = nullptr;
    std::string currentDay_;
    std::string dir_;
    std::string prefix_;
    bool consoleEcho_ = true;
    bool traceFrames_ = true;
    Logger* mirror_ = nullptr;                 // 汇总目标（本实例的行同时投递给它）
    long long bytes_ = 0;                      // 本文件已写入字节
    long long unflushed_ = 0;                  // 上次 fflush 之后写入的字节
    long long maxBytes_ = 20LL * 1024 * 1024;
    std::vector<std::string> recent_;
    size_t recentCap_ = 400;
};

} // namespace util
