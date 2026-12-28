// =============================================================================
// 命令路由：把界面来的请求分发给对应设备模块（Router 不再碰协议、地址与帧）
//
// 分工（2026-12-10 定稿）：
//   Router/Engine 只做调度：收到 {"cmd":"act","act":"OUT1_ON"} 就按名字转给 plc 模块；
//   动作名 -> 指令字/值/字数/帧 全部由 device/plc 自己查表、组帧、校验。
// 三层防护，除第一层已下移到 plc 外其余不变：
//   1) 动作表 + FuelDevice::Validate（plc 模块内）：只允许表里登记的指令/字数，坐标上限 12000；
//   2) 协议边界（omron::ValidateDmWrite）：DM 0..32767、单帧 1..8 字、字值 0..FFFF；
//   3) 设备层开关（serial.json 的 write_enabled）：整机写开关，现场可一键封死。
//
// 约定：
//   - 动作表里的地址/数值一律 16 进制书写（"0014"、"006E"），日志与文档同口径；
//   - 一条指令只做一件事，一条动作只写一个值，不做"一帧多动作"；
//   - 定位类字（D0096/D0097/D0098 的行程量）在界面与 ini 里是"十进制数"，
//     旧工程用 HEX4W2 只是在组帧时转成 4 位 16 进制显示，数值本身不是 16 进制。
//     例：4220 = 84.4 厘米（每厘米 50 单位）。这一条最容易弄错，改代码前先看 ParseWordDecimal。
// =============================================================================
#include "command_router.h"
#include "device/plc/hostlink.h"   // 只为 omron::FormatWord（日志里的 4 位十六进制显示），不组帧
#include "business/result_table.h"
#include <sstream>
#include "../core/message_def.h"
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
// digits for the frame; the number itself was never hex. 4220 = 84.4 cm at 50/1cm.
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

void CommandRouter::Init(DetectFlow* flow) {
    flow_ = flow;
    // 动作表归设备模块独有：这里不再 LoadDefaults，查表统一用 Table()（SetBus 时取到）。
    // 2026-12-01: 自动时序（SequenceRunner）已整体删除。任何到点自动下发帧的机制都不存在了，
    // 写设备只剩一条路：外部显式发一个动作名（界面按钮或命令行 --io-on/--io-off/--act）。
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
        // 读接口＝把"待取"全部取走：一帧就是长度 1 的数组，没新帧就是空数组。
        // 没有读取游标、不保留历史，取走即清空，所以本接口天然只有一个消费者。
        std::vector<DetectData> frames;
        unsigned dropped = 0;
        flow_->TakePending(frames, dropped);
        jsonx::Value arr = jsonx::Value::MakeArray();
        const size_t n = frames.size();
        for (size_t i = 0; i < n; ++i) {
            jsonx::Value d;
            if (!jsonx::parse(frames[i].ToJson(), d, nullptr)) continue;
            if (i + 1 == n) {
                // 丢帧数只挂在最后一帧上：界面据此打一条"丢帧 N"日志。
                d.set("pending_dropped", static_cast<int>(dropped));
                // 各设备模块的一行状态（按注册表合并，新模块加进来就自动出现在这里）
                if (modules_) {
                    jsonx::Value list = jsonx::Value::MakeArray();
                    for (const module::DeviceModule* m : *modules_) {
                        jsonx::Value e = jsonx::Value::MakeObject();
                        e.set("name", std::string(m->Name()));
                        e.set("info", m->Info());
                        e.set("actions", static_cast<int>(m->ActionNames().size()));
                        list.push(e);
                    }
                    d.set("modules", list);
                }
            }
            arr.push(d);
        }
        return Reply(arr);
    }
    if (cmd == rpc::kState) return Reply(ButtonState());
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
        if (!bus_) return ErrorReply("device not initialised");
        bool okAddr = false, okVal = false;
        const std::string reg = req.get("reg").asString(req.get("D_Channel").asString(""));
        const unsigned int addr = ParseRegisterLiteral(reg, true, okAddr);
        unsigned int value = 0;
        okVal = WordFromValue(req.get("value"), value);
        if (!okAddr || !okVal) return ErrorReply("invalid reg/value literal");
        Logger::Instance().Info("RPC write D" + reg + " = " + omron::FormatWord(value));
        const plc::PlcOpResult r = WriteWord("rpc:D" + reg, addr, value, addr == 0x001F);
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
        if (!bus_) return ErrorReply("device not initialised");
        const std::string startText = req.get("start").asString(req.get("D_Channel1").asString("006E"));
        bool okAddr = false;
        const unsigned int addr = ParseRegisterLiteral(startText, true, okAddr);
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
        const plc::PlcOpResult r = WriteWords("rpc:b" + startText, addr, words, false);
        ReportWrite(r, "D" + startText + "+" + std::to_string(words.size()));
        jsonx::Value d = jsonx::Value::MakeObject();
        d.set("ok", r.ok);
        d.set("tx", r.tx);
        d.set("rx", r.rx);
        d.set("end_code", r.endCode);
        d.set("message", r.message);
        return Reply(d);
    }

    if (cmd == rpc::kArRead) {
        // A 区当前位置：只读、低优先级（P3）。once/start/stop 都只是开关状态，
        // 真正的读在设备线程 PollDmExtensions 里按"帧结束再等 1 秒"的节奏发。
        if (!bus_ || !bus_->Running()) return ErrorReply("device bus not running");
        const std::string mode = req.get("mode").asString("once");
        const plc::DevResult d = bus_->ArRead("ar:" + mode, mode, 1500);
        jsonx::Value v = jsonx::Value::MakeObject();
        v.set("ok", d.ok);
        v.set("mode", mode);
        v.set("message", !d.why.empty() ? d.why : d.plc.message);
        return Reply(v);
    }

    return ErrorReply("unknown cmd \"" + cmd + "\"");
}

// ------------------------------------------------------------------ action execution

// 写动作统一出口。两条规则：
//   1. 谁想动设备，就把请求交给设备线程，自己不碰串口 —— 这样就不存在
//      "auto 线程和 UI 线程同时写、帧被撕开"的可能；
//   2. 停止类（STOP_TEST / 停止按钮）走高优先级档，排在所有普通写之前。
plc::PlcOpResult CommandRouter::ExecuteOnDevice(const std::string& tag, const std::string& act,
                                                const std::vector<unsigned int>& args, bool safety) {
    const plc::ReqPrio prio = safety ? plc::ReqPrio::Safety : plc::ReqPrio::Ops;
    if (bus_ && bus_->Running()) {
        const plc::DevResult d = bus_->Execute(tag, act, args, prio);
        plc::PlcOpResult r = d.plc;
        r.ok = d.ok;
        if (!d.ok && r.message.empty()) r.message = d.why.empty() ? "device busy" : d.why;
        return r;
    }
    // 总线不在跑就拒绝：串口只归设备线程，这里绝不再直调 dev_。
    // 引擎启动时 bus 起不来会整体失败；停机时先放 running_=false，所以这条只是兜底。
    plc::PlcOpResult r;
    r.message = "device bus not running：串口只归设备线程，请求未下发";
    Logger::Instance().Warn("ACTION " + act + " rejected: device bus not running");
    return r;
}

plc::PlcOpResult CommandRouter::WriteWord(const std::string& tag, unsigned int addr, unsigned int value,
                                             bool safety) {
    // 诊断通道专用：地址/值由调用方直接给出，不做白名单（白名单只在动作名路径上生效）。
    if (bus_ && bus_->Running()) {
        const plc::ReqPrio prio = safety ? plc::ReqPrio::Safety : plc::ReqPrio::Ops;
        const plc::DevResult d = bus_->Write(tag, addr, value, prio);
        plc::PlcOpResult r = d.plc;
        r.ok = d.ok;
        if (!d.ok && r.message.empty()) r.message = d.why.empty() ? "device busy" : d.why;
        return r;
    }
    // 总线不在跑就拒绝：诊断写也绝不直调 dev_（否则等于绕过设备线程写串口）。
    plc::PlcOpResult r;
    r.message = "device bus not running：串口只归设备线程，请求未下发";
    Logger::Instance().Warn("WRITE " + tag + " rejected: device bus not running");
    return r;
}

plc::PlcOpResult CommandRouter::WriteWords(const std::string& tag, unsigned int addr,
                                              const std::vector<unsigned int>& words, bool safety) {
    if (bus_ && bus_->Running()) {
        const plc::ReqPrio prio = safety ? plc::ReqPrio::Safety : plc::ReqPrio::Ops;
        const plc::DevResult d = bus_->WriteBatch(tag, addr, words, prio);
        plc::PlcOpResult r = d.plc;
        r.ok = d.ok;
        if (!d.ok && r.message.empty()) r.message = d.why.empty() ? "device busy" : d.why;
        return r;
    }
    // 总线不在跑就拒绝：批量写同样只走设备线程。
    plc::PlcOpResult r;
    r.message = "device bus not running：串口只归设备线程，请求未下发";
    Logger::Instance().Warn("WRITE " + tag + " rejected: device bus not running");
    return r;
}


bool CommandRouter::ExecuteAct(const std::string& name, const jsonx::Value* content, jsonx::Value*) {
    if (!table_) {
        Logger::Instance().Warn("ACTION: action table not ready (device bus not built)");
        ReportActionResult(false, 0, name, "-", "动作表未就绪（设备总线未建立）");
        return false;
    }
    const plc::ActionSpec* sp = table_->Find(name);
    if (!sp) {
        Logger::Instance().Warn("ACTION: unknown act \"" + name + "\"");
        ReportActionResult(false, 0, name, "-", "unknown action name");
        return false;
    }

    const std::string upper = Upper(sp->name);

    // ---- service-side only actions (no PLC write)
    if (sp->kind == plc::ActionKind::Local) {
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

    // ---- single word write: 动作名交给 plc 模块，地址与值由动作表决定
    if (sp->kind == plc::ActionKind::Word) {
        // 值只认动作表：请求里带 value 也忽略，不拒绝，免得旧脚本整体失败。
        if (content && content->has("value")) {
            Logger::Instance().Warn("ACTION " + sp->name +
                                    ": request value ignored, action table owns the value");
        }
        Logger::Instance().Info("ACTION " + sp->name + ": " + sp->desc);
        const plc::PlcOpResult r =
            ExecuteOnDevice("act:" + sp->name, sp->name, std::vector<unsigned int>{}, upper == "STOP_TEST");
        ReportWrite(r, sp->name + " D" + sp->reg);
        ReportActionResult(r.ok, 4, sp->name, "D" + sp->reg, r.message);

        // Side effects that belong to the business layer, not to the button.
        if (upper == "STOP_TEST") {
            flow_->StopTest();
        }
        return r.ok;
    }

    // ---- batch write (positioning parameters)
    if (sp->kind == plc::ActionKind::Batch) {
        unsigned int addr = 0;
        const bool haveAddr = plc::ParseRegOffset(sp->reg, addr);   // 只用于写完回读
        (void)haveAddr;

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
        // 字数、坐标上限的校验在 plc 模块里做（FuelDevice::Validate）；这里只把参数原样交出去。
        Logger::Instance().Info("ACTION " + sp->name + ": " + std::to_string(words.size()) +
                                " words, values=" + WordListText(words));
        // 一批定位参数必须一次下发（8 个字一帧），由 plc 模块按动作名组帧。
        const plc::PlcOpResult r =
            ExecuteOnDevice("act:" + sp->name, sp->name, words, false);
        ReportWrite(r, sp->name + " D" + sp->reg + "+" + std::to_string(words.size()));

        // 写完立即按同一地址/字数回读一次，只记日志：坐标是“发出去”还是“设备真收到”
        // 只能靠这一步区分。回读失败或值不一致都不改变本次写动作的返回值。
        // [排查期 2026-12-16] 关掉：现场口径为"除 50 字主读外一律不读"，回读是每条写后多一帧读。
        // 排查结束把 kVerifyAfterWrite 改回 true 即可恢复（代码保留）。
        constexpr bool kVerifyAfterWrite = false;
        if (kVerifyAfterWrite && r.ok && haveAddr) {
            if (bus_ && bus_->Simulate()) {
                Log("回读跳过 " + sp->name + " D" + sp->reg + "：模拟模式");
            } else if (!(bus_ && bus_->Running())) {
                // 总线已停：回读跳过，绝不在本线程直调设备读串口。
                Warn("回读跳过 " + sp->name + " D" + sp->reg + "：设备总线未运行");
            } else {
                plc::DevResult d = bus_->Read("verify:" + sp->name, addr, sp->count);
                plc::PlcOpResult rb = d.plc;
                if (!d.ok && rb.message.empty()) rb.message = d.why.empty() ? "device busy" : d.why;
                if (!rb.ok) {
                    Warn("回读失败 " + sp->name + " D" + sp->reg + " x" +
                         std::to_string(sp->count) + "：" + rb.message);
                } else if (rb.words == words) {
                    Log("回读一致 " + sp->name + " D" + sp->reg + " x" +
                        std::to_string(sp->count) + " = " + WordListText(rb.words));
                } else {
                    Warn("回读不一致 " + sp->name + " D" + sp->reg + " x" +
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
    const bool hexMode = true;  // 地址编码写死 hex（omron::kPlcEncoding），不再由配置决定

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
        const plc::PlcOpResult r = WriteWord("legacy:D" + ch, addr, value, addr == 0x001F);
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
        const plc::PlcOpResult r = WriteWords("legacy:b" + ch1, addr, words, false);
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
    // 旧台架"开始"不发帧：只置会话标志（数据行由 WPF 按秒记录）。
    Logger::Instance().Info("START_TEST: no start register - session armed locally only");
    flow_->StartTest(tag);
    // 2026-12-01: 原来这里还有一句 if (seq_.Enabled()) seq_.Start()，会自动连发点火/开阀/停机的
    // 写帧。按现场"任何情况下都不自动控制设备"的要求，已连同时序表一起删除，不再自动开火。
}

void CommandRouter::HandleStopTest() {
    Logger::Instance().Info("act STOP_TEST");
    flow_->StopTest();
    // "停止/回原点"就是动作表里的 STOP_TEST（001F:0001），地址与值由 plc 模块决定。
    const plc::PlcOpResult r =
        ExecuteOnDevice("stop:STOP_TEST", "STOP_TEST", std::vector<unsigned int>{}, true);
    ReportWrite(r, "STOP D001F");
}


// ------------------------------------------------------------------ reporting / logs

void CommandRouter::Log(const std::string& text) {
    Logger::Instance().Info(text);
    std::lock_guard<std::mutex> lk(logMu_);
    logRing_.push_back({++logSeq_, text});
    while (logRing_.size() > 400) logRing_.pop_front();
}

void CommandRouter::Warn(const std::string& text) {
    Logger::Instance().Warn(text);
    std::lock_guard<std::mutex> lk(logMu_);
    logRing_.push_back({++logSeq_, text});
    while (logRing_.size() > 400) logRing_.pop_front();
}

void CommandRouter::ReportWrite(const plc::PlcOpResult& r, const std::string& target) {
    std::ostringstream os;
    os << (r.ok ? "下发成功 " : "下发失败 ") << target
       << " tx=" << r.tx << " rx=" << r.rx << " end=" << r.endCode << " " << r.message;
    if (r.ok) Log(os.str()); else Warn(os.str());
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
    if (ok) Log(os.str()); else Warn(os.str());
}

jsonx::Value CommandRouter::ButtonState() const {
    jsonx::Value v = jsonx::Value::MakeObject();
    // UI 只拿"能不能点、是不是仿真"两个事实：动作名与寄存器地址全在 C++，
    // 界面按固定按钮调用动作名，不需要清单，也不需要地址。
    v.set("run", flow_ ? flow_->TestRunning() : false);
    // 仿真标志问设备总线（总线没上线前按仿真处理），路由不再持有 FuelDevice。
    v.set("simulate", bus_ ? bus_->Simulate() : true);
    return v;
}

// =============================================================================
// 提交路径：一条任务队列 + 一条分发线程
// ----------------------------------------------------------------------------
// 规则（与文档 §2.8 一致）：
//   1) Submit 在调用线程上只做两件事：分配结果槽、入队，然后返回 token；不等结果。
//   2) 分发线程按请求类型路由：本地动作当场做完；PLC 动作投设备队列（Post），
//      把 token 挂在 DevRequest 上，由设备线程执行完写槽。
//   3) 分发线程从不等结果——投完就取下一条。
// =============================================================================

bool CommandRouter::StartDispatch() {
    std::lock_guard<std::mutex> lk(taskMu_);
    if (dispatchRunning_) return true;
    dispatchRunning_ = true;
    dispatch_ = std::thread(&CommandRouter::DispatchLoop, this);
    return true;
}

void CommandRouter::StopDispatch() {
    {
        std::lock_guard<std::mutex> lk(taskMu_);
        if (!dispatchRunning_) return;
        dispatchRunning_ = false;
    }
    taskCv_.notify_all();
    if (dispatch_.joinable() && dispatch_.get_id() != std::this_thread::get_id()) dispatch_.join();

    // 还没处理的任务：槽直接判失效，等待方立刻醒，不会挂死。
    std::deque<std::pair<unsigned int, std::string>> dropped;
    {
        std::lock_guard<std::mutex> lk(taskMu_);
        dropped.swap(tasks_);
    }
    for (const auto& t : dropped) ResultTable::Instance().Abandon(t.first, "router stopped");
}

unsigned int CommandRouter::Submit(const std::string& requestLine) {
    const unsigned int token = ResultTable::Instance().Alloc();
    if (!token) return 0;                       // 没有空槽：直接拒，不排队
    {
        std::lock_guard<std::mutex> lk(taskMu_);
        if (!dispatchRunning_ || tasks_.size() >= kMaxTasks) {
            ResultTable::Instance().Free(token);
            return 0;
        }
        tasks_.emplace_back(token, requestLine);
    }
    taskCv_.notify_one();
    return token;
}

void CommandRouter::DispatchLoop() {
    for (;;) {
        std::pair<unsigned int, std::string> item;
        {
            std::unique_lock<std::mutex> lk(taskMu_);
            taskCv_.wait(lk, [this] { return !dispatchRunning_ || !tasks_.empty(); });
            if (!dispatchRunning_) break;
            item = tasks_.front();
            tasks_.pop_front();
        }
        ProcessSubmittedTask(item.first, item.second);
    }
}

void CommandRouter::ProcessSubmittedTask(unsigned int token, const std::string& requestLine) {
    jsonx::Value req;
    std::string err;
    if (!jsonx::parse(requestLine, req, &err)) {
        ResultTable::Instance().Complete(token, false, 3, "bad JSON: " + err, "", "", "");
        return;
    }
    const std::string cmd = req.get("cmd").asString("");
    if (cmd != rpc::kAct) {
        ResultTable::Instance().Complete(token, false, 3,
            "submit path only accepts {\"cmd\":\"act\"}", "", "", "");
        return;
    }
    const std::string act = req.get("act").asString(req.get("name").asString(""));
    if (act.empty()) {
        ResultTable::Instance().Complete(token, false, 3, "missing \"act\"", "", "", "");
        return;
    }
    HandleSubmittedAct(act, &req, token);
}

void CommandRouter::NoteSubmitted(const std::string& text) {
    std::lock_guard<std::mutex> lk(mu_);
    lastActionCode_ = 0;
    lastAction_ = text;
}

void CommandRouter::HandleSubmittedAct(const std::string& name, const jsonx::Value* content,
                                       unsigned int token) {
    if (!table_) {
        ResultTable::Instance().Complete(token, false, 3, "动作表未就绪（设备总线未建立）", "", "", "");
        return;
    }
    const plc::ActionSpec* sp = table_->Find(name);
    if (!sp) {
        Logger::Instance().Warn("ACTION: unknown act \"" + name + "\"");
        ResultTable::Instance().Complete(token, false, 3, "unknown action name: " + name, "", "", "");
        return;
    }
    const std::string upper = Upper(sp->name);

    // ---- 本地动作：不碰设备，在分发线程上当场做完 ----
    if (sp->kind == plc::ActionKind::Local) {
        if (upper == "START_TEST") {
            HandleStartTest(content ? content->get("flow").asString("") : "");
        } else if (upper == "RESET") {
            if (flow_) flow_->Reset();
        }
        NoteSubmitted(sp->name + " (local) done");
        ResultTable::Instance().Complete(token, true, 0, "local action done", "", "", "");
        return;
    }

    if (!bus_ || !bus_->Running()) {
        ResultTable::Instance().Complete(token, false, 7,
            "device bus not running (engine stopped)", "", "", "");
        return;
    }

    // ---- 需要动设备的动作：投设备队列，token 挂上去，分发线程不管结果 ----
    plc::DevRequest r;
    r.token = token;
    r.tag = "act:" + sp->name;
    r.waitMs = 0;                                   // 提交路径不 Wait
    r.prio = (upper == "STOP_TEST") ? plc::ReqPrio::Safety : plc::ReqPrio::Ops;

    if (sp->kind == plc::ActionKind::Word) {
        r.kind = plc::ReqKind::Action;
        r.action = sp->name;
    } else if (sp->kind == plc::ActionKind::Batch) {
        unsigned int addr = 0;
        if (!plc::ParseRegOffset(sp->reg, addr)) {
            ResultTable::Instance().Complete(token, false, 3,
                "bad register literal in action table: " + sp->reg, "", "", "");
            return;
        }
        r.kind = plc::ReqKind::Batch;
        r.addr = addr;

        std::vector<unsigned int> words;
        if (content && content->get("values").isArray()) {
            const jsonx::Value& vals = content->get("values");
            for (size_t i = 0; i < vals.size(); ++i) {
                unsigned int w = 0;
                if (!WordFromDecimal(vals.at(i), w)) {
                    ResultTable::Instance().Complete(token, false, 3,
                        "第 " + std::to_string(i + 1) + " 个字不是 0..65535 的整数，指令未下发", "", "", "");
                    return;
                }
                words.push_back(w);
            }
        } else if (content && !content->get("D_Data1").asString("").empty()) {
            for (int i = 1; i <= static_cast<int>(sp->count); ++i) {
                const std::string key = "D_Data" + std::to_string(i);
                unsigned int w = 0;
                if (!WordFromDecimal(content->get(key), w)) {
                    ResultTable::Instance().Complete(token, false, 3,
                        "invalid " + key + " literal, 只接受 0..65535", "", "", "");
                    return;
                }
                words.push_back(w);
            }
        }
        if (words.empty()) {
            ResultTable::Instance().Complete(token, false, 3, "no positioning values supplied", "", "", "");
            return;
        }
        r.words = words;
    } else {
        ResultTable::Instance().Complete(token, false, 3, "unsupported action kind", "", "", "");
        return;
    }

    Logger::Instance().Info("ACTION " + sp->name + ": queued (token " + std::to_string(token) + ")");
    NoteSubmitted(sp->name + " queued");
    bus_->Post(r);

    // 停止的业务副作用在这里做一次（设备层只管写 D001F=0001）。
    if (upper == "STOP_TEST" && flow_) flow_->StopTest();
}

