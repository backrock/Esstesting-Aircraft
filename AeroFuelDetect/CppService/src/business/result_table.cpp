#include "business/result_table.h"
#include "util/json_min.h"

namespace {

const char* CodeName(int rc) {
    switch (rc) {
        case 0: return "OK";
        case 1: return "E_RUNTIME";
        case 2: return "E_BUFFER";
        case 3: return "E_ARG";
        case 4: return "E_IO";
        case 5: return "E_DEVICE_BUSY";
        case 6: return "E_TIMEOUT";
        case 7: return "E_OFFLINE";
        case 8: return "E_REJECTED";
        default: return "E_UNKNOWN";
    }
}

} // namespace

ResultTable& ResultTable::Instance() {
    static ResultTable table;
    return table;
}

unsigned int ResultTable::Alloc() {
    std::lock_guard<std::mutex> lk(allocMu_);
    for (int i = 0; i < kSlots; ++i) {
        Slot& s = slots_[i];
        const unsigned int v = s.ver.load(std::memory_order_acquire);
        if ((v & 0xFFu) != Idle) continue;
        const unsigned int gen = v >> 8;
        s.ver.store((gen << 8) | Reserved, std::memory_order_release);
        return TokenOf(i, gen);
    }
    return 0;
}

void ResultTable::Free(unsigned int token) {
    const int idx = static_cast<int>(token & 0xFFu);
    if (idx < 0 || idx >= kSlots) return;
    Slot& s = slots_[idx];
    std::lock_guard<std::mutex> lk(s.mu);
    const unsigned int v = s.ver.load(std::memory_order_acquire);
    if ((v >> 8) != (token >> 8)) return;          // 不是这一代，别乱动
    s.ver.store(((v >> 8) + 1) << 8 | Idle, std::memory_order_release);
}

bool ResultTable::Complete(unsigned int token, bool ok, int code, const std::string& why,
                           const std::string& tx, const std::string& rx, const std::string& endCode) {
    const int idx = static_cast<int>(token & 0xFFu);
    if (idx < 0 || idx >= kSlots) return false;
    Slot& s = slots_[idx];
    std::lock_guard<std::mutex> lk(s.mu);
    const unsigned int v = s.ver.load(std::memory_order_acquire);
    // 只有"本代、仍在等待"的槽才接受写入：取消/超时/复用之后一律丢弃。
    if ((v >> 8) != (token >> 8) || (v & 0xFFu) != Reserved) return false;
    s.ok = ok;
    s.code = code;
    s.why = why;
    s.tx = tx;
    s.rx = rx;
    s.endCode = endCode;
    s.ver.store((v >> 8) << 8 | Filled, std::memory_order_release);
    return true;
}

int ResultTable::Take(unsigned int token, std::string& outJson) {
    const int idx = static_cast<int>(token & 0xFFu);
    if (idx < 0 || idx >= kSlots) return 2;
    Slot& s = slots_[idx];
    std::lock_guard<std::mutex> lk(s.mu);
    const unsigned int v = s.ver.load(std::memory_order_acquire);
    if ((v >> 8) != (token >> 8)) return 2;        // 已被回收/复用到别的代数
    if ((v & 0xFFu) != Filled) return 1;           // 还没好

    outJson = "{\"ok\":";
    outJson += s.ok ? "true" : "false";
    outJson += ",\"code\":\"" + std::string(CodeName(s.code)) + "\"";
    outJson += ",\"detail\":\"" + jsonx::escapeString(s.why, true) + "\"";
    outJson += ",\"tx\":\"" + jsonx::escapeString(s.tx, true) + "\"";
    outJson += ",\"rx\":\"" + jsonx::escapeString(s.rx, true) + "\"";
    outJson += ",\"end\":\"" + jsonx::escapeString(s.endCode, true) + "\"}";

    // 取走即清空：结果字段立刻释放，槽回到 Free 并换代。
    s.ok = false;
    s.code = 0;
    s.why.clear();
    s.tx.clear();
    s.rx.clear();
    s.endCode.clear();
    s.ver.store(((v >> 8) + 1) << 8 | Idle, std::memory_order_release);
    return 0;
}

void ResultTable::Abandon(unsigned int token, const std::string& why) {
    const int idx = static_cast<int>(token & 0xFFu);
    if (idx < 0 || idx >= kSlots) return;
    Slot& s = slots_[idx];
    std::lock_guard<std::mutex> lk(s.mu);
    const unsigned int v = s.ver.load(std::memory_order_acquire);
    if ((v >> 8) != (token >> 8)) return;
    s.why = why;
    s.ver.store(((v >> 8) + 1) << 8 | Idle, std::memory_order_release);
}

bool ResultTable::Pending(unsigned int token) const {
    const int idx = static_cast<int>(token & 0xFFu);
    if (idx < 0 || idx >= kSlots) return false;
    const Slot& s = slots_[idx];
    const unsigned int v = s.ver.load(std::memory_order_acquire);
    return (v >> 8) == (token >> 8) && (v & 0xFFu) == Reserved;
}

void ResultTable::Reset() {
    std::lock_guard<std::mutex> lk(allocMu_);
    for (int i = 0; i < kSlots; ++i) {
        Slot& s = slots_[i];
        std::lock_guard<std::mutex> slk(s.mu);
        const unsigned int gen = (s.ver.load(std::memory_order_acquire) >> 8) + 1;
        s.why.clear();
        s.tx.clear();
        s.rx.clear();
        s.endCode.clear();
        s.ver.store(gen << 8 | Idle, std::memory_order_release);
    }
}
