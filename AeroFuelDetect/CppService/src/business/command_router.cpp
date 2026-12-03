#include "command_router.h"
#include "util/inifile.h"
#include <cstdio>
#include <sstream>
#include "../core/message_def.h"
#include "../protocol/hostlink.h"
#include "../util/logger.h"

using util::Logger;

namespace {
// 自动时序删除后，快照里仍然要有 sequence 字段（WPF 会读它决定状态文字）。
// 恒定返回"未启用 / 未运行 / 0 步"，这样界面永远显示空闲，也不会有人以为还有自动流程。
jsonx::Value EmptySequenceState() {
    jsonx::Value v = jsonx::Value::MakeObject();
    v.set("enabled", false);
    v.set("running", false);
    v.set("index", -1);
    v.set("count", 0);
    v.set("name", std::string());
    return v;
}

std::string Upper(const std::string& s) {
    std::string r = s;
    for (char& c : r) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
    return r;
}

// Parses an address literal such as "0014" / "006E" into a numeric D offset.
unsigned int ParseRegisterLiteral(const std::string& text, bool hexMode, bool& ok) {
    ok = false;
    if (text.empty()) return 0;
    unsigned long v = 0;
    char* end = nullptr;
    v = std::strtoul(text.c_str(), &end, hexMode ? 16 : 10);
    if (end == text.c_str() || (end && *end != '\0')) return 0;
    ok = true;
    return static_cast<unsigned int>(v & 0xFFFF);
}

// Parses a data literal. Host Link word data is always hexadecimal.
unsigned int ParseWordLiteral(const std::string& text, bool& ok) {
    ok = false;
    if (text.empty()) return 0;
    char* end = nullptr;
    const unsigned long v = std::strtoul(text.c_str(), &end, 16);
    if (end == text.c_str() || (end && *end != '\0')) return 0;
    ok = true;
    return static_cast<unsigned int>(v & 0xFFFF);
}

// Accepts a word from either a JSON number or a hex string literal.
bool WordFromValue(const jsonx::Value& v, unsigned int& out) {
    if (v.isString()) {
        bool ok = false;
        out = ParseWordLiteral(v.asString(), ok);
        return ok;
    }
    if (v.isNumber()) {
        out = static_cast<unsigned int>(v.asInt(0)) & 0xFFFF;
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
    if (v < 0) return 0;
    if (v > 0xFFFF) return 0xFFFFu;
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
        out = n < 0 ? 0u : (n > 0xFFFF ? 0xFFFFu : static_cast<unsigned int>(n));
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
    actions_.Override(a);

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
            HandleStartTest();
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
        unsigned int value = sp->value;
        if (content && content->has("value")) {
            if (!WordFromValue(content->get("value"), value)) {
                ReportActionResult(false, 4, sp->name, sp->reg, "invalid value in request");
                return false;
            }
        }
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
        std::string startText = sp->reg;
        if (content) {
            const std::string override = content->get("start").asString(
                content->get("D_Channel1").asString(""));
            if (!override.empty()) startText = override;
        }
        bool okAddr = false;
        const unsigned int addr = ParseRegisterLiteral(startText, hexMode, okAddr);
        if (!okAddr || startText.empty()) {
            ReportActionResult(false, 19, sp->name, startText, "invalid start register literal");
            return false;
        }

        std::vector<unsigned int> words;
        // An absent payload, an empty "values" array and an empty D_Data1 all mean
        // "the UI did not supply coordinates", so the INI defaults must be used.
        const bool hasValues = content && content->get("values").isArray() &&
                               content->get("values").size() > 0;
        const bool callerSentNothing =
            !content || (!hasValues && content->get("D_Data1").asString("").empty());
        if (callerSentNothing && ini_ && sp->count == 8) {
            // Positioning defaults straight from IniSetting.ini: SCANSHUC11..17
            // are the seven coordinate words the old Form1C Button8 wrote to
            // D006E..D0074 (temp cal 4220/3645, heat flux cal 3073/4011, sample
            // 345/3937, safe move 1800). The 8th word is hard-coded 0 in the old
            // code (Form1C.cs Button8_Click, D_Data8 = HEX4W2(0)); SCANSHUC18 is
            // the heat capacity 227 and is NOT part of the position frame.
            const char* keys[7] = {"SCANSHUC11", "SCANSHUC12", "SCANSHUC13", "SCANSHUC14",
                                   "SCANSHUC15", "SCANSHUC16", "SCANSHUC17"};
            for (int i = 0; i < 7; ++i) {
                unsigned int w = 0;
                if (!WordFromDecimal(jsonx::Value(util::IniString(*ini_, keys[i], "")), w)) w = 0;
                words.push_back(w);
            }
            words.push_back(0u);
            Logger::Instance().Info("SEND_POSITION using IniSetting defaults (SCANSHUC11..18)");
        }
        if (words.empty() && content && content->get("values").isArray()) {
            const jsonx::Value& vals = content->get("values");
            for (size_t i = 0; i < vals.size(); ++i) {
                unsigned int w = 0;
                if (!WordFromDecimal(vals.at(i), w)) {
                    ReportActionResult(false, 19, sp->name, startText, "invalid value at index " + std::to_string(i));
                    return false;
                }
                words.push_back(w);
            }
        } else if (words.empty() && content && !content->get("D_Data1").asString("").empty()) {
            for (int i = 1; i <= static_cast<int>(sp->count); ++i) {
                const std::string key = "D_Data" + std::to_string(i);
                const jsonx::Value& v = content->get(key);
                unsigned int w = 0;
                if (!WordFromDecimal(v, w)) {
                    ReportActionResult(false, 19, sp->name, startText,
                                       "invalid " + key + " literal \"" + v.asString("") + "\"");
                    return false;
                }
                words.push_back(w);
            }
        }
        if (words.empty() || words.size() > sp->count) {
            ReportActionResult(false, 19, sp->name, startText,
                               "expected " + std::to_string(sp->count) + " words, got " +
                                   std::to_string(words.size()));
            return false;
        }
        std::ostringstream dump;
        for (size_t i = 0; i < words.size(); ++i) {
            if (i) dump << ' ';
            dump << omron::FormatWord(words[i]);
        }
        Logger::Instance().Info("ACTION " + sp->name + ": write " + std::to_string(words.size()) +
                                " words at D" + startText + " values=" + dump.str());
        // 一批定位参数必须原子下发（8 个字一次写），所以走 WriteWords 而不是循环 WriteWord。
        const device::PlcOpResult r = WriteWords("act:" + sp->name, addr, words, false);
        ReportWrite(r, sp->name + " D" + startText + "+" + std::to_string(words.size()));
        ReportActionResult(r.ok, 19, sp->name, "D" + startText, r.message);
        return r.ok;
    }

    ReportActionResult(false, 0, sp->name, "-", "unsupported action kind");
    return false;
}

// Legacy ALabel10a protocol from the first skeleton: still accepted through
// {"cmd":"act","ALabel10a":4,...} so an old script keeps working.
bool CommandRouter::HandleLegacyAction(const jsonx::Value& c) {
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

void CommandRouter::HandleStartTest() {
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
        // (old Form1D sets LabelRUN1 = 1 and opens the CSV). Keep that behaviour.
        Logger::Instance().Info("START_TEST: no start register configured - session armed locally only");
    }
    flow_->StartTest();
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
    v.set("session_csv", flow_ ? flow_->SessionCsvPath() : "");
    v.set("continuous_csv", flow_ ? flow_->ContinuousCsvPath() : "");
    // Everything the UI needs to render buttons correctly, without knowing a register.
    v.set("actions", actions_.Catalog());
    v.set("position_start", actions_.PositionStart());
    v.set("sequence", EmptySequenceState());   // 结构保留，恒为"未启用/未运行"
    v.set("seq_text", std::string());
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
    if (flow_) {
        v.set("session_csv", flow_->SessionCsvPath());
        v.set("continuous_csv", flow_->ContinuousCsvPath());
    }
    v.set("actions", actions_.Catalog());
    v.set("position_start", actions_.PositionStart());
    v.set("sequence", EmptySequenceState());
    return v;
}

