#include "hostlink.h"
#include <chrono>
#include <cstdio>
#include <sstream>
#include "util/logger.h"

namespace omron {

static const char kCR = '\r';

std::string ComputeFcs(const std::string& body) {
    unsigned char fcs = 0;
    for (unsigned char c : body) fcs ^= c;
    char buf[4];
    std::snprintf(buf, sizeof(buf), "%02X", static_cast<unsigned>(fcs));
    return std::string(buf);
}

std::string BuildFrame(int unit, const std::string& command, const std::string& params) {
    // '@' + unit (2 BCD digits) + command + params
    char unitBuf[8];
    std::snprintf(unitBuf, sizeof(unitBuf), "%02d", (unit < 0 ? 0 : (unit > 31 ? 31 : unit)));
    std::string body;
    body += '@';
    body += unitBuf;
    body += command;
    body += params;
    const std::string fcs = ComputeFcs(body);
    return body + fcs + "*" + kCR;
}

std::string FormatAddress(unsigned int addr, AddrEncoding enc) {
    char buf[8];
    if (enc == AddrEncoding::Bcd) std::snprintf(buf, sizeof(buf), "%04u", addr);
    else std::snprintf(buf, sizeof(buf), "%04X", addr);
    return std::string(buf);
}

std::string FormatWord(unsigned int value) {
    char buf[8];
    std::snprintf(buf, sizeof(buf), "%04X", value & 0xFFFFu);
    return std::string(buf);
}

std::string FormatCount6(unsigned int count) {
    char buf[10];
    std::snprintf(buf, sizeof(buf), "%06X", count & 0xFFFFFFu);
    return std::string(buf);
}

// ---- Host Link FINS ("FA") framing: exactly what the original VB/C# bench sends ----
// Verified sample (DM0000, 50 words): @00FA0000000000101820000000032 (+FCS "*\r")
// Verified sample (D0014 <- 0001)   : @00FA00000000001028200140000010001 (+FCS "*\r")
static std::string FinsHead(int unit, char code /* '1' */, const char* cmd2 /* "01"/"02" */,
                            const char* area = "82") {
    char unitBuf[8];
    std::snprintf(unitBuf, sizeof(unitBuf), "%02d", (unit < 0 ? 0 : (unit > 31 ? 31 : unit)));
    std::string body;
    body += '@';
    body += unitBuf;
    body += "FA";
    body += "0000000000";   // fixed 10 chars used by the original software
    body += code;           // '1'
    body += cmd2;           // "01" read / "02" write
    body += area;           // FINS memory area code: "82" DM, "B0" CIO word
    return body;
}

const char* const kAreaDm = "82";
const char* const kAreaCio = "B0";

std::string BuildFinsReadFrameArea(int unit, const std::string& areaCode, unsigned int addr,
                                   unsigned int count) {
    std::string body = FinsHead(unit, '1', "01", areaCode.c_str());
    body += FormatAddress(addr, AddrEncoding::Hex);
    body += FormatCount6(count);
    return body + ComputeFcs(body) + "*" + kCR;
}

std::string BuildFinsReadFrame(int unit, unsigned int dmAddr, unsigned int count) {
    std::string body = FinsHead(unit, '1', "01");
    body += FormatAddress(dmAddr, AddrEncoding::Hex);
    body += FormatCount6(count);
    return body + ComputeFcs(body) + "*" + kCR;
}

std::string BuildFinsWriteFrame(int unit, unsigned int dmAddr, const std::vector<unsigned int>& words) {
    std::string body = FinsHead(unit, '1', "02");
    body += FormatAddress(dmAddr, AddrEncoding::Hex);
    body += FormatCount6(static_cast<unsigned int>(words.size()));
    for (unsigned int w : words) body += FormatWord(w);
    return body + ComputeFcs(body) + "*" + kCR;
}

bool ParseFinsResponse(const std::string& rx, std::vector<unsigned int>& words,
                       std::string& endCode, std::string& message) {
    words.clear();
    endCode.clear();
    if (rx.size() < 23 || rx[0] != '@') {
        message = "malformed response (no leading '@' or too short: " + std::to_string(rx.size()) + " chars)";
        return false;
    }
    if (rx.find('?') != std::string::npos) {
        message = "PLC answered '?' (command rejected / FCS error)";
        return false;
    }
    const std::size_t star = rx.rfind('*');
    if (star == std::string::npos || star < 3) {
        message = "malformed response (missing '*' terminator)";
        return false;
    }
    const std::string body = rx.substr(0, star - 2);          // without FCS
    const std::string fcsRx = rx.substr(star - 2, 2);
    const std::string fcsCalc = ComputeFcs(body);
    if (fcsRx != fcsCalc) {
        message = "FCS mismatch rx=" + fcsRx + " calc=" + fcsCalc;
        return false;
    }
    if (body.size() < 23) {
        message = "response header incomplete (" + std::to_string(body.size()) + " chars)";
        return false;
    }
    // Header: '@' + 22 chars (11 bytes) ; the FINS end code is the last 2 bytes of it.
    endCode = body.substr(19, 4);
    const std::string data = body.substr(23);
    for (size_t i = 0; i + 4 <= data.size(); i += 4) {
        unsigned int w = 0;
        if (!ParseWord(data.substr(i, 4), w)) {
            message = "bad data word at offset " + std::to_string(i);
            return false;
        }
        words.push_back(w);
    }
    if (endCode != "0000") {
        const std::string code2 = endCode.substr(2, 2);
        message = "FINS end code " + endCode + ": " + EndCodeText(code2);
        return false;
    }
    message = "ok";
    return true;
}

bool ParseWord(const std::string& text, unsigned int& out) {
    if (text.size() != 4) return false;
    unsigned int v = 0;
    for (char c : text) {
        v <<= 4;
        if (c >= '0' && c <= '9') v |= static_cast<unsigned>(c - '0');
        else if (c >= 'A' && c <= 'F') v |= static_cast<unsigned>(c - 'A' + 10);
        else if (c >= 'a' && c <= 'f') v |= static_cast<unsigned>(c - 'a' + 10);
        else return false;
    }
    out = v;
    return true;
}

std::string EndCodeText(const std::string& code) {
    if (code == "00" || code == "0000" || code == "00000000") return "normal completion";
    if (code == "01") return "not executed in RUN mode (switch PLC to MONITOR)";
    if (code == "02") return "not executed in MONITOR mode";
    if (code == "03") return "not executed in PROGRAM mode";
    if (code == "04") return "undefined command";
    if (code == "05") return "not executable in current mode / option board absent";
    if (code == "13") return "FCS error";
    if (code == "14") return "format error";
    if (code == "15") return "data error (address or value out of range)";
    if (code == "18") return "frame length error";
    if (code == "19") return "not executable (fatal error)";
    if (code == "20") return "protected: cannot write to this area";
    if (code == "21") return "area is read-only in current mode";
    if (code == "23") return "no UM / program missing";
    if (code == "A3") return "aborted by FINS command";
    if (code == "A4") return "aborted due to parity/overrun";
    if (code == "A5") return "aborted due to FCS or frame error";
    if (code == "A8") return "aborted due to timeout";
    return "unknown end code";
}

bool HostLink::Open(const HostLinkConfig& cfg, std::string& err) {
    cfg_ = cfg;
    okCount_ = errCount_ = 0;
    if (!serial_.Open(cfg.serial, err)) return false;
    util::Logger::SerialLog().Info("HostLink open: unit=" + std::to_string(cfg.unit) +
                                 " addrEncoding=" + (cfg.encoding == AddrEncoding::Hex ? "hex" : "bcd"));
    return true;
}

void HostLink::Close() { serial_.Close(); }

bool HostLink::SendAndReceive(const std::string& frame, std::string& rx, HostLinkResult& res) {
    std::string err;
    serial_.FlushInput();
    if (!serial_.Write(frame, err)) {
        res.message = "write failed: " + err;
        if (traceEnabled_ && trace_) trace_("TX-ERR " + res.message);
        return false;
    }
    if (traceEnabled_ && trace_) trace_("TX " + util::frameToText(frame));

    // Read until '*' + CR or timeout. Host Link responses are pure ASCII.
    const auto deadline = std::chrono::steady_clock::now() +
                          std::chrono::milliseconds(cfg_.responseTimeoutMs);
    rx.clear();
    while (std::chrono::steady_clock::now() < deadline) {
        std::string chunk;
        if (!serial_.ReadExact(1, chunk, err)) break;
        rx += chunk;
        if (rx.size() >= 2 && rx[rx.size() - 2] == '*' && rx.back() == kCR) break;
        if (rx.size() > 1024) break; // runaway guard
    }
    if (traceEnabled_ && trace_) trace_("RX " + util::frameToText(rx));
    if (rx.empty()) {
        res.timedOut = true;
        res.message = "no response (timeout " + std::to_string(cfg_.responseTimeoutMs) + "ms)";
        return false;
    }
    return true;
}

bool ParseResponseFrame(const std::string& rx, const std::string& expectCmd,
                        HostLinkResult& res, std::vector<unsigned int>& words) {
    words.clear();
    res.rx = rx;
    if (rx.size() < 9 || rx[0] != '@') {
        res.message = "malformed response (no leading '@' or too short)";
        return false;
    }
    const std::size_t star = rx.rfind('*');
    if (star == std::string::npos || star + 1 >= rx.size()) {
        res.message = "malformed response (missing '*' terminator)";
        return false;
    }
    if (star < 2) { res.message = "malformed response (no FCS)"; return false; }
    const std::string body = rx.substr(0, star - 2);
    const std::string fcsRx = rx.substr(star - 2, 2);
    const std::string fcsCalc = ComputeFcs(body);
    if (fcsRx != fcsCalc) {
        res.message = "FCS mismatch rx=" + fcsRx + " calc=" + fcsCalc;
        return false;
    }
    if (body.size() < 7) { res.message = "response body too short"; return false; }
    const std::string cmd = body.substr(3, 2);
    if (cmd != expectCmd) {
        res.message = "command echo mismatch (expect " + expectCmd + " got " + cmd + ")";
        return false;
    }
    res.endCode = body.substr(5, 2);
    const std::string data = body.substr(7);
    if (res.endCode == "00") {
        for (size_t i = 0; i + 4 <= data.size(); i += 4) {
            unsigned int w = 0;
            if (!ParseWord(data.substr(i, 4), w)) {
                res.message = "bad data word at " + std::to_string(i);
                return false;
            }
            words.push_back(w);
        }
        res.ok = true;
        res.message = "ok";
    } else {
        res.ok = false;
        res.message = "end code " + res.endCode + ": " + EndCodeText(res.endCode);
    }
    return res.ok;
}

bool HostLink::ParseResponse(const std::string& rx, const std::string& expectCmd, HostLinkResult& res) {
    const bool ok = ParseResponseFrame(rx, expectCmd, res, lastWords_);
    return ok;
}

HostLinkResult HostLink::Execute(const std::string& command, const std::string& params,
                                 unsigned int expectedWords, bool expectNoData) {
    std::lock_guard<std::mutex> lk(mu_);
    HostLinkResult res;
    res.tx = BuildFrame(cfg_.unit, command, params);
    std::string rx;
    if (!SendAndReceive(res.tx, rx, res)) {
        ++errCount_;
        return res;
    }
    if (!ParseResponse(rx, command, res)) {
        ++errCount_;
        return res;
    }
    if (expectNoData) {
        if (!res.rx.empty() && res.rx.size() > 11) {
            // Response had unexpected payload.
        }
    } else if (expectedWords > 0 && lastWords_.size() != expectedWords) {
        res.ok = false;
        res.message = "word count mismatch: expect " + std::to_string(expectedWords) +
                      " got " + std::to_string(lastWords_.size());
        ++errCount_;
        return res;
    }
    ++okCount_;
    return res;
}

HostLinkResult HostLink::ReadArea(const std::string& cmd, unsigned int startAddr, unsigned int count) {
    std::ostringstream params;
    params << FormatAddress(startAddr, cfg_.encoding) << FormatWord(count);
    return Execute(cmd, params.str(), count, false);
}

HostLinkResult HostLink::ReadDM(unsigned int startAddr, unsigned int count) {
    if (cfg_.mode == ProtoMode::FinsFa) return FinsRead(startAddr, count);
    // C-mode: RD accepts at most 30 words for the first frame.
    if (count > 30) count = 30;
    return ReadArea("RD", startAddr, count);
}

HostLinkResult HostLink::WriteDM(unsigned int startAddr, const std::vector<unsigned int>& words) {
    if (cfg_.mode == ProtoMode::FinsFa) return FinsWrite(startAddr, words);
    std::ostringstream params;
    params << FormatAddress(startAddr, cfg_.encoding);
    for (unsigned int w : words) params << FormatWord(w);
    return Execute("WD", params.str(), 0, true);
}

HostLinkResult HostLink::FinsRead(unsigned int startAddr, unsigned int count) {
    std::lock_guard<std::mutex> lk(mu_);
    HostLinkResult res;
    if (count == 0) count = 1;
    if (count > static_cast<unsigned int>(cfg_.maxWordsPerRead))
        count = static_cast<unsigned int>(cfg_.maxWordsPerRead);
    lastWords_.clear();
    res.tx = BuildFinsReadFrame(cfg_.unit, startAddr, count);
    // cfg_.retries is how many extra frames may be sent after a failed exchange
    // (service.json "retries": 2 -> at most 3 frames). The old bench also sent the
    // same frame twice, so a duplicate is harmless for the PLC.
    const int attempts = (cfg_.retries > 0 ? cfg_.retries : 0) + 1;
    std::string rx;
    for (int a = 0; a < attempts; ++a) {
        res = HostLinkResult();
        res.tx = BuildFinsReadFrame(cfg_.unit, startAddr, count);
        if (!SendAndReceive(res.tx, rx, res)) {
            if (a + 1 < attempts) {
                if (traceEnabled_ && trace_) trace_("RETRY " + std::to_string(a + 1) + " read D" +
                                                    FormatAddress(startAddr, cfg_.encoding) + " after: " + res.message);
                continue;
            }
            ++errCount_;
            return res;
        }
        res.rx = rx;
        std::string msg, code;
        if (!ParseFinsResponse(rx, lastWords_, code, msg)) {
            res.message = msg;
            res.endCode = code;
            if (a + 1 < attempts) {
                if (traceEnabled_ && trace_) trace_("RETRY " + std::to_string(a + 1) + " read after: " + msg);
                continue;
            }
            ++errCount_;
            return res;
        }
        res.endCode = code;
        res.ok = true;
        res.message = "ok (" + std::to_string(lastWords_.size()) + " words)";
        if (lastWords_.size() < count)
            res.message += " [short frame: expected " + std::to_string(count) + "]";
        ++okCount_;
        return res;
    }
    ++errCount_;
    return res;
}

HostLinkResult HostLink::FinsReadArea(const std::string& areaCode, unsigned int startAddr,
                                      unsigned int count) {
    std::lock_guard<std::mutex> lk(mu_);
    HostLinkResult res;
    if (count == 0) count = 1;
    if (count > static_cast<unsigned int>(cfg_.maxWordsPerRead))
        count = static_cast<unsigned int>(cfg_.maxWordsPerRead);
    lastWords_.clear();
    const int attempts = (cfg_.retries > 0 ? cfg_.retries : 0) + 1;
    std::string rx;
    for (int a = 0; a < attempts; ++a) {
        res = HostLinkResult();
        res.tx = BuildFinsReadFrameArea(cfg_.unit, areaCode, startAddr, count);
        if (!SendAndReceive(res.tx, rx, res)) {
            if (a + 1 < attempts) continue;
            ++errCount_;
            return res;
        }
        res.rx = rx;
        std::string msg, code;
        if (!ParseFinsResponse(rx, lastWords_, code, msg)) {
            res.message = msg;
            res.endCode = code;
            if (a + 1 < attempts) continue;
            ++errCount_;
            return res;
        }
        res.endCode = code;
        res.ok = true;
        res.message = "ok (" + std::to_string(lastWords_.size()) + " words)";
        ++okCount_;
        return res;
    }
    ++errCount_;
    return res;
}

bool ValidateDmWrite(unsigned int dmAddr, const std::vector<unsigned int>& words, std::string& why) {
    why.clear();
    if (words.empty()) {
        why = "拒绝写入：没有数据字";
        return false;
    }
    if (words.size() > 8) {
        why = "拒绝写入：一次最多 8 个字，收到 " + std::to_string(words.size()) + " 个";
        return false;
    }
    if (dmAddr > 0x7FFFu) {
        why = "拒绝写入：地址 D" + FormatAddress(dmAddr, AddrEncoding::Hex) +
              " 超过 DM 上限 D32767";
        return false;
    }
    const unsigned int end = dmAddr + static_cast<unsigned int>(words.size());
    if (end > 0x8000u) {   // 0x8000 只是边界，不是机器地址
        why = "拒绝写入：D" + FormatAddress(dmAddr, AddrEncoding::Hex) + " 起 " +
              std::to_string(words.size()) + " 个字越过 DM 末尾 D32767";
        return false;
    }
    for (size_t i = 0; i < words.size(); ++i) {
        if (words[i] > 0xFFFFu) {
            why = "拒绝写入：第 " + std::to_string(i + 1) + " 个字 " +
                  std::to_string(words[i]) + " 超过 65535";
            return false;
        }
    }
    return true;
}

HostLinkResult HostLink::FinsWrite(unsigned int startAddr, const std::vector<unsigned int>& words) {
    std::lock_guard<std::mutex> lk(mu_);
    HostLinkResult res;
    std::string why;
    if (!ValidateDmWrite(startAddr, words, why)) { res.message = why; ++errCount_; return res; }
    const int attempts = (cfg_.retries > 0 ? cfg_.retries : 0) + 1;
    std::string rx;
    for (int a = 0; a < attempts; ++a) {
        res = HostLinkResult();
        res.tx = BuildFinsWriteFrame(cfg_.unit, startAddr, words);
        if (res.tx.size() > 1024) {
            res.message = "拒绝写入：帧长度 " + std::to_string(res.tx.size()) + " 超过上限 1024";
            ++errCount_;
            return res;
        }
        if (!SendAndReceive(res.tx, rx, res)) {
            if (a + 1 < attempts) {
                if (traceEnabled_ && trace_) trace_("RETRY " + std::to_string(a + 1) + " write D" +
                                                    FormatAddress(startAddr, cfg_.encoding) + " after: " + res.message);
                continue;
            }
            ++errCount_;
            return res;
        }
        res.rx = rx;
        std::vector<unsigned int> dummy;
        std::string msg, code;
        if (!ParseFinsResponse(rx, dummy, code, msg)) {
            res.message = msg;
            res.endCode = code;
            if (a + 1 < attempts) {
                if (traceEnabled_ && trace_) trace_("RETRY " + std::to_string(a + 1) + " write after: " + msg);
                continue;
            }
            ++errCount_;
            return res;
        }
        res.endCode = code;
        res.ok = true;
        res.message = "ok (wrote " + std::to_string(words.size()) + " word(s))";
        ++okCount_;
        return res;
    }
    ++errCount_;
    return res;
}

HostLinkResult HostLink::ReadStatus() { return Execute("MS", "01", 0, false); }
HostLinkResult HostLink::ReadFault() { return Execute("MF", "00", 0, false); }

} // namespace omron
