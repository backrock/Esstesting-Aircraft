#pragma once
// Thread-safe file logger. Also keeps an in-memory ring for recent lines so the
// UI "system log" panel can be primed after a reconnect.
#include <string>
#include <mutex>
#include <vector>
#include <cstdio>

namespace util {

// Converts a raw byte stream into a printable form: "<HEX>" plus an ASCII view.
// Example: 40 30 30 52 ... | @ 0 0 R ...
std::string frameToText(const std::string& bytes);

class Logger {
public:
    static Logger& Instance();

    // dir: target directory; filePrefix: e.g. "service". Creates the directory.
    void Init(const std::string& dir, const std::string& filePrefix, bool consoleEcho = true);
    void Shutdown();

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
    Logger() = default;
    void Write(const char* level, const std::string& msg);
    void RollIfNeeded(); // new file per day, locked while writing

    mutable std::mutex mu_;
    FILE* fp_ = nullptr;
    std::string currentDay_;
    std::string dir_;
    std::string prefix_;
    bool consoleEcho_ = true;
    bool traceFrames_ = true;
    long long bytes_ = 0;                 // bytes in the current part
    long long maxBytes_ = 20LL * 1024 * 1024;
    std::vector<std::string> recent_;
    size_t recentCap_ = 400;
};

} // namespace util
