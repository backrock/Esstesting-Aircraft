// =============================================================================
// 命令路由：把界面来的"动作名/寄存器读写"转成对 FuelDevice 的调用
//
// 三层防护，缺一不可（顺序从上到下）：
//   1) 业务白名单（write_guard）：只允许现场确认过的 DM 指令，其余一律拒绝；
//   2) 协议边界（omron::ValidateDmWrite）：DM 0..32767、单帧 1..8 字、字值 0..FFFF；
//   3) 设备层开关（service.json 的 write_enabled）：整机写开关，现场可一键封死。
//
// 约定：
//   - 路由表里的地址/数值一律 16 进制书写（"0014"、"006E"），日志与文档同口径；
//   - 一条指令只做一件事，一条动作只写一个值，不做"一帧多动作"；
//   - 定位类字（D0096/D0097/D0098 的行程量）在界面与 ini 里是"十进制数"，
//     旧工程用 HEX4W2 只是在组帧时转成 4 位 16 进制显示，数值本身不是 16 进制。
//     例：4220 = 84.4 mm（每毫米 50 脉冲）。这一条最容易弄错，改代码前先看 ParseWordDecimal。
// =============================================================================
#include "command_router.h"
#include "write_guard.h"
#include <cstdio>
#include <sstream>
#include "../core/message_def.h"
#include "../protocol/hostlink.h"
#include "../util/logger.h"

using util::Logger;

namespace {

// 全部转大写，用于动作名/参数名比对（配置里大小写不统一时也能命中）。
std::string Upper(const std::string& s) {
    std::string r = s;
    for (char& c : r) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
    return r;
}

std::string WordListText(const std::vector<unsigned int>& words) {
    std::ostringstream os;
    for (size_t i = 0; i < words.size(); ++i) {
        if (i) os << ' ';
        os << omron::FormatWord(words[i]);
    }
    return os.str();
}

// Parses an address literal such as "0014" / "006E" into a numeric D offset.
// 把 "0014" / "006E" 这类指令字解析成 DM 偏移。
// hexMode=true（默认）按 16 进制；超过 0xFFFF 直接判非法，不做截断（宁可拒绝也不写错地址）。
unsigned int ParseRegisterLiteral(const std::string& text, bool hexMode, bool& ok) {
    ok = false;
    if (text.empty()) return 0;
    unsigned long v = 0;
    char* end = nullptr;
    v = std::strtoul(text.c_str(), &end, hexMode ? 16 : 10);
    if (end == text.c_str() || (end && *end != '\0')) return 0;
    if (v > 0xFFFFu) return 0;   // 地址是 4 位十六进制，超出直接判非法，不截断
    ok = true;
    return static_cast<unsigned int>(v);
}

// Parses a data literal. Host Link word data is always hexadecimal.
unsigned int ParseWordLiteral(const std::string& text, bool& ok) {
    ok = false;
    if (text.empty()) return 0;
    char* end = nullptr;
    const unsigned long v = std::strtoul(text.c_str(), &end, 16);
    if (end == text.c_str() || (end && *end != '\0')) return 0;
    if (v > 0xFFFFu) return 0;   // 一个字最大 65535
    ok = true;
    return static_cast<unsigned int>(v);
}

// Accepts a word from either a JSON number or a hex string literal.
bool WordFromValue(const jsonx::Value& v, unsigned int& out) {
    if (v.isString()) {
        bool ok = false;
        out = ParseWordLiteral(v.asString(), ok);
        return ok;
    }
    if (v.isNumber()) {
        const long long n = v.asInt(0);
        if (n < 0 || n > 0xFFFF) return false;   // 不截断，超范围交给调用方报错
        out = static_cast<unsigned int>(n);
        return true;
    }
    return false;
}

// Positioning words are DECIMAL in the UI and in IniSetting.ini. The old Form1C
// passed them through HEX4W2(), which only turned the decimal number into 4 hex
// digits for the frame; the number itself was never hex. 4220 = 84.4 mm at 50/1mm.
unsigned int ParseWordDecimal(const std::string& text, bool& ok) {
    ok = false;
    if (text.empty()) return 0;
    char* end = nullptr;
    const long v = std::strtol(text.c_str(), &end, 10);
    if (end == text.c_str() || (end && *end != '\0')) return 0;
    ok = true;
    if (v < 0) { ok = false; return 0; }
    if (v > 0xFFFF) { ok = false; return 0; }   // 不钳位，超范围直接拒绝
    return static_cast<unsigned int>(v);
}

bool WordFromDecimal(const jsonx::Value& v, unsigned int& out) {
    if (v.isString()) {
        bool ok = false;
        out = ParseWordDecimal(v.asString(), ok);
        return ok;
    }
    if (v.isNumber()) {
        const long long n = v.asInt(0);
        if (n < 0 || n > 0xFFFF) return false;   // 不钳位
        out = static_cast<unsigned int>(n);
        return true;
    }
    return false;
}
} // namespace

void CommandRouter::Init(device::FuelDevice* dev, DetectFlow* flow) {
    dev_ = dev;
    flow_ = flow;
    // 2026-12-01: 自动时序（SequenceRunner）已整体删除。任何到点自动下发帧的机制都不存在了，
    // 写设备只剩一条路：外部显式发一个动作名（界面按钮或命令行 --io-on/--io-off/--act）。
}

void CommandRouter::Configure(const jsonx::Value& cfg) {
    const jsonx::Value& a = cfg.get("actions");

    actions_.LoadDefaults();

    startRegister_ = a.get("start_register").asString("");
    startValue_ = static_cast<unsigned int>(a.get("start_value").asInt(1));
    stopRegister_ = a.get("stop_register").asString("001F");
    stopValue_ = static_cast<unsigned int>(a.get("stop_value").asInt(1));
    // 不再读 sequence / sequence_enabled：那份"到点自动写"的表已经连同代码一起删掉。
}

// ------------------------------------------------------------------ request dispatch

std::string CommandRouter::Reply(const jsonx::Value& data) {
    jsonx::Value root = jsonx::Value::MakeObject();
    root.set("ok", true);
    root.set("data", data);
    return root.dump(false, true);
}

std::string CommandRouter::ErrorReply(const std::string& error) {
    jsonx::Value root = jsonx::Value::MakeObject();
    root.set("ok", false);
    root.set("error", error);
    return root.dump(false, true);
}

std::string CommandRouter::HandleRequest(const std::string& requestLine) {
    jsonx::Value req;
    std::string err;
    if (!jsonx::parse(requestLine, req, &err)) return ErrorReply("bad JSON: " + err);

    const std::string cmd = req.get("cmd").asString("");
    if (cmd.empty()) {
        // No topic_id frames any more: the UI calls, it does not subscribe.
        return ErrorReply("missing \"cmd\" (topic_id messages are no longer accepted)");
    }

    if (cmd == rpc::kPing) {
        jsonx::Value d = jsonx::Value::MakeObject();
        d.set("service", "CppService");
        d.set("protocol", std::string("direct-call rpc"));
        return Reply(d);
    }
    if (cmd == rpc::kSnapshot) {
        if (!flow_) return ErrorReply("flow not initialised");
        jsonx::Value d;
        if (!jsonx::parse(flow_->LastData().ToJson(), d, nullptr)) return ErrorReply("snapshot serialisation failed");
        return Reply(d);
    }
    if (cmd == rpc::kState) return Reply(ButtonState());
    if (cmd == rpc::kConfig) return Reply(GlobalConfig());
    if (cmd == rpc::kLogs) {
        const unsigned long long since = static_cast<unsigned long long>(req.get("since").asInt(0));
        jsonx::Value d = jsonx::Value::MakeObject();
        jsonx::Value arr = jsonx::Value::MakeArray();
        unsigned long long cursor = since;
        {
            std::lock_guard<std::mutex> lk(logMu_);
            for (const auto& e : logRing_) {
                if (e.first <= since) continue;
                jsonx::Value item = jsonx::Value::MakeObject();
                item.set("id", static_cast<double>(e.first));
                item.set("text", e.second);
                arr.push(item);
                cursor = e.first;
            }
            if (cursor < logSeq_ && logRing_.empty()) cursor = logSeq_;
        }
        d.set("lines", arr);
        d.set("cursor", static_cast<double>(cursor));
        return Reply(d);
    }
    if (cmd == rpc::kAct) {
        const std::string act = req.get("act").asString(req.get("name").asString(""));
        if (act.empty()) return ErrorReply("missing \"act\"");
        const bool ok = ExecuteAct(act, &req, nullptr);
        jsonx::Value d = jsonx::Value::MakeObject();
        d.set("ok", ok);
        d.set("act", act);
        {
            std::lock_guard<std::mutex> lk(mu_);
            d.set("detail", lastAction_);
            d.set("action_code", lastActionCode_);
        }
        d.set("state", ButtonState());
        return Reply(d);
    }
    if (cmd == rpc::kWrite) {
        if (!allowRawWrite_)
            return ErrorReply("raw register write is diagnostic-only; restart with --allow-raw-write");
        if (!dev_) return ErrorReply("device not initialised");
        bool okAddr = false, okVal = false;
        const std::string reg = req.get("reg").asString(req.get("D_Channel").asString(""));
        const unsigned int addr = ParseRegisterLiteral(reg, dev_->PlcAddressEncoding() != "bcd", okAddr);
        unsigned int value = 0;
        okVal = WordFromValue(req.get("value"), value);
        if (!okAddr || !okVal) return ErrorReply("invalid reg/value literal");
        Logger::Instance().Info("RPC write D" + reg + " = " + omron::FormatWord(value));
        const device::PlcOpResult r = WriteWord("rpc:D" + reg, addr, value, addr == 0x001F);
        ReportWrite(r, "D" + reg);
        jsonx::Value d = jsonx::Value::MakeObject();
        d.set("ok", r.ok);
        d.set("tx", r.tx);
        d.set("rx", r.rx);
        d.set("end_code", r.endCode);
        d.set("message", r.message);
        return Reply(d);
    }
    if (cmd == rpc::kBatch) {
        if (!allowRawWrite_)
            return ErrorReply("raw batch write is diagnostic-only; restart with --allow-raw-write");
        if (!dev_) return ErrorReply("device not initialised");
        const std::string startText = req.get("start").asString(req.get("D_Channel1").asString("006E"));
        bool okAddr = false;
        const unsigned int addr = ParseRegisterLiteral(startText, dev_->PlcAddressEncoding() != "bcd", okAddr);
        if (!okAddr) return ErrorReply("invalid start register literal");

        std::vector<unsigned int> words;
        if (req.get("values").isArray()) {
            const jsonx::Value& vals = req.get("values");
            for (size_t i = 0; i < vals.size(); ++i) {
                unsigned int w = 0;
                if (!WordFromValue(vals.at(i), w)) return ErrorReply("invalid value at index " + std::to_string(i));
                words.push_back(w);
            }
        }
        if (words.empty()) return ErrorReply("empty values array");
        Logger::Instance().Info("RPC batch write " + std::to_string(words.size()) + " words at D" + startText);
        const device::PlcOpResult r = WriteWords("rpc:b" + startText, addr, words, false);
        ReportWrite(r, "D" + startText + "+" + std::to_string(words.size()));
        jsonx::Value d = jsonx::Value::MakeObject();
        d.set("ok", r.ok);
        d.set("tx", r.tx);
        d.set("rx", r.rx);
        d.set("end_code", r.endCode);
        d.set("message", r.message);
        return Reply(d);
    }

    return ErrorReply("unknown cmd \"" + cmd + "\"");
}

// ------------------------------------------------------------------ action execution

// 写动作统一出口。两条规则：
//   1. 谁想动设备，就把请求交给设备线程，自己不碰串口 —— 这样就不存在
//      "auto 线程和 UI 线程同时写、帧被撕开"的可能；
//   2. 停止类（STOP_TEST / 停止按钮）走高优先级档，排在所有普通写之前。
device::PlcOpResult CommandRouter::WriteWord(const std::string& tag, unsigned int addr, unsigned int value,
                                             bool safety) {
    // 白名单闸门：正常模式只允许动作表登记的地址/字数；原始诊断模式才放行。
    if (!allowRawWrite_ && !business::IsAllowedWrite(addr, 1)) {
        device::PlcOpResult r;
        r.ok = false;
        r.message = business::WriteRejectReason(addr, 1);
        Logger::Instance().Warn("PLC write blocked (" + tag + "): " + r.message);
        return r;
    }
    if (bus_ && bus_->Running()) {
        const device::ReqPrio prio = safety ? device::ReqPrio::Safety : device::ReqPrio::Ops;
        const device::DevResult d = bus_->Write(tag, addr, value, prio);
        device::PlcOpResult r = d.plc;
        r.ok = d.ok;
        if (!d.ok && r.message.empty()) r.message = d.why.empty() ? "device busy" : d.why;
        return r;
    }
    return dev_->WriteRegister(addr, value);
}

device::PlcOpResult CommandRouter::WriteWords(const std::string& tag, unsigned int addr,
                                              const std::vector<unsigned int>& words, bool safety) {
    if (!allowRawWrite_ && !business::IsAllowedWrite(addr, static_cast<unsigned int>(words.size()))) {
        device::PlcOpResult r;
        r.ok = false;
        r.message = business::WriteRejectReason(addr, static_cast<unsigned int>(words.size()));
        Logger::Instance().Warn("PLC write blocked (" + tag + "): " + r.message);
        return r;
    }
    // 坐标批次的硬上限是 12000（安全位置）。不是 65535：65535 只是 16 位字的
    // 表示范围，超过 12000 的坐标一律不发给设备。原始诊断模式保留完整字范围。
    if (!allowRawWrite_) {
        for (size_t i = 0; i < words.size(); ++i) {
            if (words[i] > 12000u) {
                device::PlcOpResult r;
                r.ok = false;
                char reg[16];
                std::snprintf(reg, sizeof(reg), "D%04X", addr & 0xFFFFu);
                r.message = "拒绝写入：" + std::string(reg) + " 第 " + std::to_string(i + 1) +
                            " 个字 " + std::to_string(words[i]) +
                            " 超过坐标安全上限 12000，指令未下发";
                Logger::Instance().Warn("PLC write blocked (" + tag + "): " + r.message);
                return r;
            }
        }
    }
    if (bus_ && bus_->Running()) {
        const device::ReqPrio prio = safety ? device::ReqPrio::Safety : device::ReqPrio::Ops;
        const device::DevResult d = bus_->WriteBatch(tag, addr, words, prio);
        device::PlcOpResult r = d.plc;
        r.ok = d.ok;
        if (!d.ok && r.message.empty()) r.message = d.why.empty() ? "device busy" : d.why;
        return r;
    }
    return dev_->WriteRegisters(addr, words);
}


bool CommandRouter::ExecuteAct(const std::string& name, const jsonx::Value* content, jsonx::Value*) {
    const business::ActionSpec* sp = actions_.Find(name);
    if (!sp) {
        Logger::Instance().Warn("ACTION: unknown act \"" + name + "\"");
        ReportActionResult(false, 0, name, "-", "unknown action name");
        return false;
    }

    const std::string upper = Upper(sp->name);
    const bool hexMode = (dev_ && dev_->PlcAddressEncoding() != "bcd");

    // ---- service-side only actions (no PLC write)
    if (sp->kind == business::ActionKind::Local) {
        if (upper == "START_TEST") {
            // 流程编排在 WPF；WPF 开会话时用 flow 字段给出流程名（TEMP/HEAT/SAMPLE），
            // 这里只把它记进会话状态用于日志，不解释流程，也不落任何文件。
            HandleStartTest(content ? content->get("flow").asString("") : "");
            ReportActionResult(true, 0, sp->name, "-", "test session started");
        } else if (upper == "RESET") {
            flow_->Reset();
            ReportActionResult(true, 0, sp->name, "-", "counters cleared");
        } else {
            ReportActionResult(true, 0, sp->name, "-", "local action acknowledged");
        }
        return true;
    }

    // ---- single word write
    if (sp->kind == business::ActionKind::Word) {
        bool okAddr = false;
        const unsigned int addr = ParseRegisterLiteral(sp->reg, hexMode, okAddr);
        if (!okAddr || sp->reg.empty()) {
            ReportActionResult(false, 4, sp->name, sp->reg, "invalid register literal in action map");
            return false;
        }
        // 值只认动作表：请求里带 value 也忽略，不拒绝，免得旧脚本整体失败。
        if (content && content->has("value")) {
            Logger::Instance().Warn("ACTION " + sp->name +
                                    ": request value ignored, action table owns the value");
        }
        const unsigned int value = sp->value;
        Logger::Instance().Info("ACTION " + sp->name + ": write D" + sp->reg + " = " +
                                omron::FormatWord(value) + " (" + sp->desc + ")");
        const device::PlcOpResult r = WriteWord("act:" + sp->name, addr, value, upper == "STOP_TEST");
        ReportWrite(r, sp->name + " D" + sp->reg);
        ReportActionResult(r.ok, 4, sp->name, "D" + sp->reg, r.message);

        // Side effects that belong to the business layer, not to the button.
        if (upper == "STOP_TEST") {
            flow_->StopTest();
        }
        return r.ok;
    }

    // ---- batch write (positioning parameters)
    if (sp->kind == business::ActionKind::Batch) {
        bool okAddr = false;
        const unsigned int addr = ParseRegisterLiteral(sp->reg, hexMode, okAddr);
        if (!okAddr || sp->reg.empty()) {
            ReportActionResult(false, 19, sp->name, sp->reg, "invalid start register literal");
            return false;
        }
        // 起始地址由动作表钉死。请求里带 start/D_Channel1 且和动作表不一致的，
        // 一律拒绝，防止把“保存定位”重定向到别的寄存器。
        if (content) {
            const std::string override = content->get("start").asString(
                content->get("D_Channel1").asString(""));
            if (!override.empty()) {
                bool okOverride = false;
                const unsigned int overrideAddr = ParseRegisterLiteral(override, hexMode, okOverride);
                if (!okOverride || overrideAddr != addr) {
                    ReportActionResult(false, 19, sp->name, "D" + sp->reg,
                                       sp->name + " 的起始地址固定为 D" + sp->reg +
                                           "，请求里的 start=" + override + " 已拒绝，指令未下发");
                    return false;
                }
            }
        }

        std::vector<unsigned int> words;
        // 坐标必须由 WPF 明确给出；没有默认值、不再回头读 IniSetting。
        if (content && content->get("values").isArray()) {
            const jsonx::Value& vals = content->get("values");
            for (size_t i = 0; i < vals.size(); ++i) {
                unsigned int w = 0;
                if (!WordFromDecimal(vals.at(i), w)) {
                    ReportActionResult(false, 19, sp->name, "D" + sp->reg,
                                       "第 " + std::to_string(i + 1) + " 个字不是 0..65535 的整数，指令未下发");
                    return false;
                }
                words.push_back(w);
            }
        } else if (content && !content->get("D_Data1").asString("").empty()) {
            for (int i = 1; i <= static_cast<int>(sp->count); ++i) {
                const std::string key = "D_Data" + std::to_string(i);
                const jsonx::Value& v = content->get(key);
                unsigned int w = 0;
                if (!WordFromDecimal(v, w)) {
                    ReportActionResult(false, 19, sp->name, "D" + sp->reg,
                                       "invalid " + key + " literal \"" + v.asString("") +
                                           "\"（只接受 0..65535），指令未下发");
                    return false;
                }
                words.push_back(w);
            }
        }
        // 必须正好等于动作表定义的字数：8 个就 8 个，4 个就 4 个。
        // 少写会把上一次的旧值留在后面几个寄存器里，整批坐标就不可信了。
        if (words.size() != sp->count) {
            ReportActionResult(false, 19, sp->name, "D" + sp->reg,
                               sp->name + " 需要正好 " + std::to_string(sp->count) +
                                   " 个字，收到 " + std::to_string(words.size()) +
                                   " 个，指令未下发");
            return false;
        }
        Logger::Instance().Info("ACTION " + sp->name + ": write " + std::to_string(words.size()) +
                                " words at D" + sp->reg + " values=" + WordListText(words));
        // 一批定位参数必须原子下发（8 个字一次写），所以走 WriteWords 而不是循环 WriteWord。
        const device::PlcOpResult r = WriteWords("act:" + sp->name, addr, words, false);
        ReportWrite(r, sp->name + " D" + sp->reg + "+" + std::to_string(words.size()));

        // 写完立即按同一地址/字数回读一次，只记日志：坐标是“发出去”还是“设备真收到”
        // 只能靠这一步区分。回读失败或值不一致都不改变本次写动作的返回值，也不改
        // 界面返回文案，避免把一次成功的下发误报成失败。
        if (r.ok && dev_) {
            if (dev_->Simulate()) {
                Log("回读跳过 " + sp->name + " D" + sp->reg + "：模拟模式");
            } else {
                device::PlcOpResult rb;
                if (bus_ && bus_->Running()) {
                    device::DevResult d = bus_->Read("verify:" + sp->name, addr, sp->count);
                    rb = d.plc;
                    if (!d.ok && rb.message.empty()) rb.message = d.why.empty() ? "device busy" : d.why;
                } else {
                    rb = dev_->ReadRegisters(addr, sp->count);
                }
                if (!rb.ok) {
                    Log("回读失败 " + sp->name + " D" + sp->reg + " x" +
                        std::to_string(sp->count) + "：" + rb.message);
                } else if (rb.words == words) {
                    Log("回读一致 " + sp->name + " D" + sp->reg + " x" +
                        std::to_string(sp->count) + " = " + WordListText(rb.words));
                } else {
                    Log("回读不一致 " + sp->name + " D" + sp->reg + " x" +
                        std::to_string(sp->count) + " 写=[" + WordListText(words) +
                        "] 读回=[" + WordListText(rb.words) + "]");
                }
            }
        }
        ReportActionResult(r.ok, 19, sp->name, "D" + sp->reg, r.message);
        return r.ok;
    }

    ReportActionResult(false, 0, sp->name, "-", "unsupported action kind");
    return false;
}

// Legacy ALabel10a protocol from the first skeleton: still accepted through
// {"cmd":"act","ALabel10a":4,...} so an old script keeps working.
bool CommandRouter::HandleLegacyAction(const jsonx::Value& c) {
    if (!allowRawWrite_) {
        ReportActionResult(false, 0, "(legacy)", "-",
                           "legacy raw action is diagnostic-only; restart with --allow-raw-write");
        return false;
    }
    const int action = static_cast<int>(c.get("ALabel10a").asInt(c.get("aLabel10a").asInt(0)));
    const bool hexMode = (dev_ && dev_->PlcAddressEncoding() != "bcd");

    if (action == 4) {
        const std::string ch = c.get("D_Channel").asString(c.get("d_channel").asString(""));
        const std::string data = c.get("D_Data").asString(c.get("d_data").asString(""));
        bool okAddr = false, okVal = false;
        const unsigned int addr = ParseRegisterLiteral(ch, hexMode, okAddr);
        const unsigned int value = ParseWordLiteral(data, okVal);
        if (!okAddr || !okVal) {
            ReportActionResult(false, action, "(legacy)", ch, "invalid D_Channel/D_Data literal");
            return false;
        }
        Logger::Instance().Info("LEGACY action 4: write D" + ch + " = " + data);
        const device::PlcOpResult r = WriteWord("legacy:D" + ch, addr, value, addr == 0x001F);
        ReportWrite(r, "D" + ch);
        ReportActionResult(r.ok, action, "(legacy)", "D" + ch, r.message);
        if (addr == 0x001F && value == 1) {
            flow_->StopTest();
        }
        return r.ok;
    }

    if (action == 19) {
        const std::string ch1 = c.get("D_Channel1").asString(c.get("d_channel1").asString("006E"));
        bool okAddr = false;
        const unsigned int addr = ParseRegisterLiteral(ch1, hexMode, okAddr);
        if (!okAddr) {
            ReportActionResult(false, action, "(legacy)", ch1, "invalid D_Channel1 literal");
            return false;
        }
        std::vector<unsigned int> words;
        std::ostringstream dump;
        for (int i = 1; i <= 8; ++i) {
            const std::string key = "D_Data" + std::to_string(i);
            const std::string text = c.get(key).asString();
            bool okVal = false;
            const unsigned int v = ParseWordLiteral(text, okVal);
            if (!okVal) {
                ReportActionResult(false, action, "(legacy)", ch1, "invalid " + key + " literal \"" + text + "\"");
                return false;
            }
            words.push_back(v);
            if (i > 1) dump << ' ';
            dump << omron::FormatWord(v);
        }
        Logger::Instance().Info("LEGACY action 19: write 8 words at D" + ch1 + " values=" + dump.str());
        const device::PlcOpResult r = WriteWords("legacy:b" + ch1, addr, words, false);
        ReportWrite(r, "D" + ch1 + "+8");
        ReportActionResult(r.ok, action, "(legacy)", "D" + ch1 + "+8", r.message);
        return r.ok;
    }

    Logger::Instance().Warn("LEGACY action: unsupported ALabel10a=" + std::to_string(action) +
                            " (raw=" + c.dump(false, true) + ")");
    ReportActionResult(false, action, "(legacy)", "-", "unsupported action code");
    return false;
}

void CommandRouter::HandleStartTest(const std::string& tag) {
    Logger::Instance().Info("act START_TEST");
    if (!startRegister_.empty()) {
        bool ok = false;
        const unsigned int addr = ParseRegisterLiteral(startRegister_, dev_->PlcAddressEncoding() != "bcd", ok);
        if (ok) {
            const device::PlcOpResult r = WriteWord("start:" + startRegister_, addr, startValue_, false);
            ReportWrite(r, "START D" + startRegister_);
        }
    } else {
        // The legacy bench does not write a start register: it only arms the session
        // (old Form1D sets LabelRUN1 = 1; data files are written by WPF now).
        Logger::Instance().Info("START_TEST: no start register configured - session armed locally only");
    }
    flow_->StartTest(tag);
    // 2026-12-01: 原来这里还有一句 if (seq_.Enabled()) seq_.Start()，会自动连发点火/开阀/停机的
    // 写帧。按现场"任何情况下都不自动控制设备"的要求，已连同时序表一起删除，不再自动开火。
}

void CommandRouter::HandleStopTest() {
    Logger::Instance().Info("act STOP_TEST");
    flow_->StopTest();
    if (!stopRegister_.empty()) {
        bool ok = false;
        const unsigned int addr = ParseRegisterLiteral(stopRegister_, dev_->PlcAddressEncoding() != "bcd", ok);
        if (ok) {
            const device::PlcOpResult r = WriteWord("stop:" + stopRegister_, addr, stopValue_, true);
            ReportWrite(r, "STOP D" + stopRegister_);
        }
    }
}

// ------------------------------------------------------------------ reporting / logs

void CommandRouter::Log(const std::string& text) {
    Logger::Instance().Info(text);
    std::lock_guard<std::mutex> lk(logMu_);
    logRing_.push_back({++logSeq_, text});
    while (logRing_.size() > 400) logRing_.pop_front();
}

void CommandRouter::ReportWrite(const device::PlcOpResult& r, const std::string& target) {
    std::ostringstream os;
    os << (r.ok ? "下发成功 " : "下发失败 ") << target
       << " tx=" << r.tx << " rx=" << r.rx << " end=" << r.endCode << " " << r.message;
    Log(os.str());
}

void CommandRouter::ReportActionResult(bool ok, int code, const std::string& act,
                                       const std::string& target, const std::string& detail) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        lastActionCode_ = code;
        lastAction_ = detail;
    }
    std::ostringstream os;
    os << "动作 " << act << " target=" << target << " " << (ok ? "OK" : "FAIL") << " : " << detail;
    Log(os.str());
}

jsonx::Value CommandRouter::ButtonState() const {
    jsonx::Value v = jsonx::Value::MakeObject();
    v.set("run", flow_ ? flow_->TestRunning() : false);
    v.set("simulate", dev_ ? dev_->Simulate() : true);
    v.set("write_enabled", dev_ ? dev_->WriteEnabled() : false);
    v.set("addr_encoding", dev_ ? dev_->PlcAddressEncoding() : "hex");
    // Everything the UI needs to render buttons correctly, without knowing a register.
    v.set("actions", actions_.Catalog());
    v.set("position_start", actions_.PositionStart());
    return v;
}

jsonx::Value CommandRouter::GlobalConfig() const {
    jsonx::Value v = jsonx::Value::MakeObject();
    if (dev_) {
        v.set("simulate", dev_->Simulate());
        v.set("write_enabled", dev_->WriteEnabled());
        v.set("addr_encoding", dev_->PlcAddressEncoding());
        v.set("config", dev_->RawConfig().get("channels"));
    }
    v.set("actions", actions_.Catalog());
    v.set("position_start", actions_.PositionStart());
    return v;
}

