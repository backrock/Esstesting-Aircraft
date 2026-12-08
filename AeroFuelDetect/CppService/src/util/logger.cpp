#include "logger.h"
#include "fileio.h"
#include <windows.h>
#include <chrono>
#include <ctime>
#include <iostream>
#include <sstream>

namespace util {

std::string frameToText(const std::string& bytes) {
    if (bytes.empty()) return "<empty>";
    std::ostringstream os;
    os << "len=" << bytes.size() << " hex=[";
    for (size_t i = 0; i < bytes.size(); ++i) {
        if (i) os << ' ';
        const int b = static_cast<unsigned char>(bytes[i]);
        char buf[4];
        std::snprintf(buf, sizeof(buf), "%02X", b);
        os << buf;
    }
    os << "] ascii=[";
    for (size_t i = 0; i < bytes.size(); ++i) {
        const int b = static_cast<unsigned char>(bytes[i]);
        if (b < 0x20 || b > 0x7E) os << '.';
        else os << static_cast<char>(b);
    }
    os << ']';
    return os.str();
}

Logger& Logger::Instance() {
    static Logger inst;
    return inst;
}

Logger& Logger::SerialLog() {
    static Logger inst;
    return inst;
}

Logger& Logger::ModbusLog() {
    static Logger inst;
    return inst;
}

Logger::~Logger() { Shutdown(); }

void Logger::Init(const std::string& dir, const std::string& filePrefix, bool consoleEcho) {
    std::lock_guard<std::mutex> lk(mu_);
    dir_ = dir;
    prefix_ = filePrefix;
    consoleEcho_ = consoleEcho;
    // EnsureDirUtf8 instead of std::filesystem: the log dir also sits under the
    // Chinese project path, where the narrow filesystem call silently does nothing.
    EnsureDirUtf8(dir_);
    // 换目录/前缀：关掉旧句柄，强制按新参数重新打开。
    if (fp_) {
        std::fflush(fp_);
        std::fclose(fp_);
        fp_ = nullptr;
    }
    currentDay_.clear();
    unflushed_ = 0;
    dirty_ = false;
    RollIfNeeded();                       // 句柄一次打开，之后一直开着
    if (started_) return;
    started_ = true;
    stopping_ = false;
    flusher_ = std::thread(&Logger::FlusherLoop, this);
}

void Logger::Shutdown() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (!started_) {
            if (fp_) { std::fflush(fp_); std::fclose(fp_); fp_ = nullptr; }
            return;
        }
        stopping_ = true;
    }
    cv_.notify_all();
    if (flusher_.joinable()) flusher_.join();
    std::lock_guard<std::mutex> lk(mu_);
    started_ = false;
    stopping_ = false;
    if (fp_) {
        std::fflush(fp_);
        std::fclose(fp_);
        fp_ = nullptr;
    }
    dirty_ = false;
    unflushed_ = 0;
}

void Logger::Flush() {
    std::lock_guard<std::mutex> lk(mu_);
    if (!fp_) return;
    std::fflush(fp_);
    dirty_ = false;
    unflushed_ = 0;
}

static std::string nowDayString() {
    const auto now = std::chrono::system_clock::now();
    const std::time_t t = std::chrono::system_clock::to_time_t(now);
    std::tm tmv{};
    localtime_s(&tmv, &t);
    char buf[16];
    std::snprintf(buf, sizeof(buf), "%04d%02d%02d", tmv.tm_year + 1900, tmv.tm_mon + 1, tmv.tm_mday);
    return std::string(buf);
}

static std::string nowStamp() {
    const auto now = std::chrono::system_clock::now();
    const std::time_t t = std::chrono::system_clock::to_time_t(now);
    const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(now.time_since_epoch()).count() % 1000;
    std::tm tmv{};
    localtime_s(&tmv, &t);
    char buf[32];
    std::snprintf(buf, sizeof(buf), "%04d-%02d-%02d %02d:%02d:%02d.%03lld",
                  tmv.tm_year + 1900, tmv.tm_mon + 1, tmv.tm_mday,
                  tmv.tm_hour, tmv.tm_min, tmv.tm_sec, static_cast<long long>(ms));
    return std::string(buf);
}

// 持锁调用：打开或按天/体积换文件。
void Logger::RollIfNeeded() {
    const std::string day = nowDayString();
    // Reopen when the day changes OR when the current part reached the size cap.
    if (fp_ && day == currentDay_ && (maxBytes_ <= 0 || bytes_ < maxBytes_)) return;
    if (fp_) {
        std::fflush(fp_);
        std::fclose(fp_);
        fp_ = nullptr;
    }
    dirty_ = false;
    unflushed_ = 0;
    currentDay_ = day;
    if (dir_.empty()) return;
    // Pick the first part of today that still has room: core_20261201.log,
    // core_20261201_2.log, _3.log ... A 24h run with TRACE on must not end up
    // as one multi-hundred-MB file.
    int part = 1;
    std::string path;
    long long size = 0;
    for (;;) {
        path = dir_ + "\\" + prefix_ + "_" + day;
        if (part > 1) path += "_" + std::to_string(part);
        path += ".log";
        size = 0;
        if (maxBytes_ > 0) {
            // UTF-8 path aware: std::filesystem::file_size returns -1 under the
            // Chinese project directory, which would silently disable the cap.
            const long long sz = FileSizeUtf8(path);
            if (sz >= 0) size = sz;
            if (size >= maxBytes_) { ++part; continue; }
        }
        break;
    }
    fp_ = util::FopenUtf8(path, "a");
    if (fp_) {
        bytes_ = size;
        std::fprintf(fp_, "# --- session start %s (part %d) ---\n", nowStamp().c_str(), part);
        std::fflush(fp_);
        bytes_ += 60;                      // 上面那行的大致长度，只用于体积上限判断
    }
}

// 后台线程：只负责把 CRT 缓冲刷到硬盘，不持有日志内容。
void Logger::FlusherLoop() {
    std::unique_lock<std::mutex> lk(mu_);
    for (;;) {
        cv_.wait_for(lk, std::chrono::milliseconds(500));
        if (stopping_) break;
        if (fp_ && dirty_) {
            std::fflush(fp_);
            dirty_ = false;
            unflushed_ = 0;
        }
    }
    if (fp_) {
        std::fflush(fp_);
        dirty_ = false;
        unflushed_ = 0;
    }
}

// 只有持锁的调用方碰文件；echo 与 mirror 在锁外做，避免两把锁嵌套。
void Logger::Emit(const char* level, const std::string& msg, bool echo, bool allowMirror) {
    const std::string line = nowStamp() + " [" + level + "] " + msg;
    {
        std::lock_guard<std::mutex> lk(mu_);
        recent_.push_back(std::string(level) + " " + msg);
        if (recent_.size() > recentCap_)
            recent_.erase(recent_.begin(), recent_.begin() + (recent_.size() - recentCap_) / 2);
        if (started_) {
            RollIfNeeded();
            if (fp_) {
                std::fputs(line.c_str(), fp_);
                std::fputc('\n', fp_);
                const long long n = static_cast<long long>(line.size()) + 1;
                bytes_ += n;
                unflushed_ += n;
                dirty_ = true;
                if (level[0] == 'E' || level[0] == 'W' || unflushed_ >= (64LL << 10)) {
                    std::fflush(fp_);
                    dirty_ = false;
                    unflushed_ = 0;
                }
            }
        }
    }
    if (echo && consoleEcho_) {
        std::cout << line << '\n';
        std::cout.flush();
    }
    if (allowMirror && mirror_) mirror_->WriteMirrored(level, msg);
}

void Logger::Write(const char* level, const std::string& msg) {
    Emit(level, msg, true, true);
}

void Logger::WriteMirrored(const char* level, const std::string& msg) {
    // 汇总端不再二次转发；echo 交给目标自己的 consoleEcho_ 决定，
    // 这样控制台仍然只有一份全量输出。
    Emit(level, msg, true, false);
}

void Logger::Info(const std::string& msg) { Write("INFO", msg); }
void Logger::Warn(const std::string& msg) { Write("WARN", msg); }
void Logger::Error(const std::string& msg) { Write("ERROR", msg); }
void Logger::Debug(const std::string& msg) { Write("DEBUG", msg); }

void Logger::Trace(const std::string& msg) {
    if (!traceFrames_) return;
    Write("FRAME", msg);
}

std::vector<std::string> Logger::RecentLines(size_t maxCount) const {
    std::lock_guard<std::mutex> lk(mu_);
    if (recent_.size() <= maxCount) return recent_;
    return std::vector<std::string>(recent_.end() - static_cast<ptrdiff_t>(maxCount), recent_.end());
}

} // namespace util
