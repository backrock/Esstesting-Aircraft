// =============================================================================
// Omron Host Link 主站实现（中文速读说明）
//
// 现场用的是 FINS/FA 帧（ProtoMode::FinsFa），不是普通 C-mode 的 RR/WD：
//   读：@ 00 FA 0000000000 1 01 82 <地址4位HEX> <字数6位HEX> FCS * CR
//   写：@ 00 FA 0000000000 1 02 82 <地址4位HEX> <字数6位HEX> <数据4位HEX × N> FCS * CR
//   - 地址按 16 进制写（D0110 -> "006E"），不是 BCD；
//   - 区域码 82=DM 区，B0=CIO 字区（内置模拟量输入在 CIO）；
//   - FCS 是帧首 '@' 到 FCS 之前所有 ASCII 字节的异或，取低 8 位转大写 16 进制；
//   - 响应以 '*' + CR 结束，正常结束码 FINS 为 "0000"，C-mode 为 "00"。
//
// 本文件只做「组帧 / 收帧 / 校验 / 解析」四件事，不含任何业务判断；
// 业务层（command_router / write_guard）在上层决定写什么、能不能写。
// =============================================================================
#include "hostlink.h"
#include <chrono>
#include <cstdio>
#include <sstream>
#include "util/logger.h"

namespace omron {

static const char kCR = '\r';

// FCS：逐字节异或（从帧首 '@' 起到 FCS 字段之前），结果取低 8 位，输出 2 位大写 16 进制。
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
// FINS/FA 公共帧头：'@' + 站号(2) + "FA" + 固定 10 个 '0' + '1' + 命令码(01 读 / 02 写) + 区域码。
// 说明：
//   - 站号 0..31，超出范围按边界钳位；现场 unit=00。
//   - "0000000000" 是原 VB 上位机固定发的 10 个 0（无实际语义，但 PLC 只认这个长度）。
//   - 区域码：82 = DM 区，B0 = CIO 字区。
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

// 解析 FINS 响应（离线也可单独测试）：
//   rx[0]          = '@'
//   rx[19..22]     = FINS 结束码（4 位 16 进制，"0000" 正常）
//   rx[23..]       = 数据字，每 4 个字符一个字，全部按 16 进制解析
//   rx 末尾         = FCS(2) + '*' + CR，FCS 不对直接判失败
// 注意：PLC 收到错帧会回一个 '?'，这里单独给出可读提示，避免只看到 "malformed"。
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

// 打开串口并重置统计计数。打开失败时 err 里是平台层给的原文（如"端口被占用"）。
bool HostLink::Open(const HostLinkConfig& cfg, std::string& err) {
    cfg_ = cfg;
    okCount_ = errCount_ = 0;
    if (!serial_.Open(cfg.serial, err)) return false;
    util::Logger::SerialLog().Info("HostLink open: unit=" + std::to_string(cfg.unit) +
                                 " addrEncoding=" + (cfg.encoding == AddrEncoding::Hex ? "hex" : "bcd"));
    return true;
}

void HostLink::Close() { serial_.Close(); }

// 一次完整收发：先清接收缓冲（丢掉上一次残留），发帧，然后一直收到 '*' + CR 为止。
// 说明：
//   - 超时由 HostLinkConfig::responseTimeoutMs 控制（默认 600 ms）；
//   - 单帧最多读 1024 字符，防止串口被噪声灌爆（正常 50 字响应是 227 字符）；
//   - 无论成功失败都会走 trace 回调，日志里能看到原始 TX/RX 帧（16 进制/可见字符）。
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

// 上层统一入口：本项目（FinsFa）直接转 FinsRead；C 模式只保留给别的工作台兼容。
HostLinkResult HostLink::ReadDM(unsigned int startAddr, unsigned int count) {
    if (cfg_.mode == ProtoMode::FinsFa) return FinsRead(startAddr, count);
    // C-mode: RD accepts at most 30 words for the first frame.
    if (count > 30) count = 30;
    return ReadArea("RD", startAddr, count);
}

// 写完成后 PLC 不回数据，只回结束码，所以这里 expectedWords=0、expectNoData=true。
HostLinkResult HostLink::WriteDM(unsigned int startAddr, const std::vector<unsigned int>& words) {
    if (cfg_.mode == ProtoMode::FinsFa) return FinsWrite(startAddr, words);
    std::ostringstream params;
    params << FormatAddress(startAddr, cfg_.encoding);
    for (unsigned int w : words) params << FormatWord(w);
    return Execute("WD", params.str(), 0, true);
}

// 读 DM 区（FINS/FA）：一次最多 maxWordsPerRead 个字（默认 50），失败按 retries 重发。
// 说明：
//   - retries=2 表示失败后最多再发 2 帧，总共 3 次；
//   - PLC 对重复读是幂等的，重发不会产生副作用；
//   - 收到字数少于请求数时不判失败，只在 message 里标注 "[short frame]"，
//     由上层决定要不要补读。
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
    // 与 FinsRead 完全同构，区别只在区域码：B0=CIO（内置模拟量输入在这里）、82=DM、B1=WR。
    // 探针台（--probe*）用它读 CIO，DM 区域读一律走 FinsRead。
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
        // 半截应答不能算成功：调用方按"字数 = 请求数"逐字搬走，
        // 少回来的那几格会沿用上一次的旧值，看上去像"读到了但不动"。
        // 所以这里按 FINS 请求的字数硬校验，少了就是失败（可重发）。
        if (lastWords_.size() < count) {
            res.ok = false;
            res.message = "short frame: got " + std::to_string(lastWords_.size()) +
                          " words, expected " + std::to_string(count);
            if (a + 1 < attempts) continue;
            ++errCount_;
            return res;
        }
        res.ok = true;
        res.message = "ok (" + std::to_string(lastWords_.size()) + " words)";
        ++okCount_;
        return res;
    }
    ++errCount_;
    return res;
}

// 协议层硬边界校验（与业务白名单分开，两层都要过）：
//   - 至少 1 个字、最多 8 个字（一帧 8 字 = 32 个 HEX 字符，仍在 1024 以内）；
//   - 起始地址不得大于 0x7FFF（D32767），且 起始地址 + 字数 不得越过 0x8000；
//   - 每个字必须在 0x0000..0xFFFF 之间。
// 返回 false 时 why 里是给现场看的中文原因，日志可直接抄。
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

// 写 DM 区（FINS/FA）：先过协议层边界校验，再按 retries 重发。
// 注意：写是不幂等的，重发同一帧仍然安全（写同样的值），但绝不允许上层在一帧内
// 携带多个语义（一条指令只对应一个写值），否则重发会重复触发不同动作。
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

// MS/MF 是 C 模式的状态/故障查询命令，仅探针台与老工作台使用；
// 本项目判断设备状态不靠这两个命令，而是读 DM0024 的位（见 fuel_device.cpp）。
HostLinkResult HostLink::ReadStatus() { return Execute("MS", "01", 0, false); }
HostLinkResult HostLink::ReadFault() { return Execute("MF", "00", 0, false); }

} // namespace omron
