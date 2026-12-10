#include "action_map.h"
#include "../protocol/hostlink.h"
#include <algorithm>
#include <cctype>

namespace business {

// 动作种类转字符串（"local"/"word"/"batch"），写进给界面的动作目录。
const char* ActionKindName(ActionKind k) {
    switch (k) {
    case ActionKind::Local: return "local";
    case ActionKind::Word: return "word";
    case ActionKind::Batch: return "batch";
    }
    return "word";
}

static std::string Upper(const std::string& s) {
    std::string r = s;
    for (char& c : r) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
    return r;
}

ActionMap::ActionMap() { LoadDefaults(); }

// 内置动作表（照旧界面行为）。注意：
//   - 每条都是"一个动作 -> 一条指令 -> 一个写值"，不允许一条指令挂两个语义；
//   - 这里的 0014/0015/0016 是指令字（DM 偏移），日志里一律 16 进制书写；
//   - BURNER_ON/OFF 旧页面别名已删（与 OUT2_ON/OFF 同址同值，留着就是一条指令两个名字）。
void ActionMap::LoadDefaults() {
    specs_.clear();
    positionStart_ = "006E";

    auto word = [&](const char* name, const char* reg, unsigned int value, const char* desc) {
        ActionSpec s;
        s.name = name;
        s.kind = ActionKind::Word;
        s.reg = reg;
        s.value = value;
        s.desc = desc;
        specs_.push_back(s);
    };
    auto local = [&](const char* name, const char* desc) {
        ActionSpec s;
        s.name = name;
        s.kind = ActionKind::Local;
        s.desc = desc;
        specs_.push_back(s);
    };

    // Three digital outputs of the burner / ignition cabinet.
    // D0015 is the ignition relay: 1 = ignite, 0 = flame out (old Form8B/8C/8D/8E Button5 "点火").
    word("OUT1_ON",  "0014", 0x0001, "Output 1 ON (gas supply)");
    word("OUT1_OFF", "0014", 0x0000, "Output 1 OFF");
    word("OUT2_ON",  "0015", 0x0001, "Ignition ON (D0015=1)");
    word("OUT2_OFF", "0015", 0x0000, "Ignition OFF / flame out (D0015=0)");
    word("OUT3_ON",  "0016", 0x0001, "Output 3 ON");
    word("OUT3_OFF", "0016", 0x0000, "Output 3 OFF");

    // Two distinct tail registers, verified against the old sources:
    //   D001E=1  "test end"  - Form8B/8C/8D/8E write it after the report is saved
    //   D001F=1  "home"      - Form1D stage 12 and Form1C Button11
    word("TEST_END", "001E", 0x0001, "Test end (D001E=1; old Form8B..8E tail)");
    word("STOP_TEST", "001F", 0x0001, "Return to origin (D001F=1; old Form1D tail / Form1C origin button)");

    // 2026-12-10: 旧 Form8B..8E 页面专属的动作已全部删除，理由如下（别再加回来）：
    //   SUB_A~SUB_D 写 0022/0023/0024/0025，PLC 交叉引用表里这 4 个字"零接收 / 恒 0"，
    //     属纯空写；其中 0022 还是 PLC 的"执行样品位置"字，写 1 会被当成位置序号 1；
    //     0024 又是限位状态字，写 1 会把"未到位"覆盖成"已到位"。
    //   BURNER_ON/OFF 与 OUT2_ON/OFF 完全同址同值（0015:1 / 0015:0），只是旧按钮的叫法，
    //     留着就是一条指令两个名字，违反"一条指令一个语义"。
    //   SEND_POSITION_4 写 002D~0030，PLC 侧同样零引用，页面也已不存在，无人可调。

    // Mode selection (D96/D97/D98 = temperature calibration / heat-flux calibration / sample test).
    word("MODE_TEMP_CAL",   "0096", 0x0001, "Temperature calibration mode");
    word("MODE_HEAT_CAL",   "0097", 0x0001, "Heat flux calibration mode");
    word("MODE_SAMPLE_TEST", "0098", 0x0001, "Sample test mode");

    // Position batch: 8 words starting at D006E, values entered by the operator.
    {
        ActionSpec s;
        s.name = "SEND_POSITION";
        s.kind = ActionKind::Batch;
        s.reg = positionStart_;
        s.count = 8;
        s.desc = "Send 8 positioning parameters";
        specs_.push_back(s);
    }
    // SEND_POSITION_4 已随旧 Form8A 页面一起删除（地址 002D~0030 在 PLC 侧零引用）。

    local("START_TEST", "Start test session (arms the session; no PLC write)");
    // 2026-12-01: SEQ_START / SEQ_ABORT 已删除。自动时序整个移除，动作表里也不再保留
    // 这两个名字，免得有人以为还能"启动自动流程"。
    local("RESET",      "Clear counters (no PLC write)");
}

void ActionMap::Override(const jsonx::Value& actionsCfg) {
    if (!actionsCfg.isObject()) return;

    const std::string pos = actionsCfg.get("position_start").asString("");
    if (!pos.empty()) {
        positionStart_ = pos;
        ActionSpec* p = Mutable("SEND_POSITION");
        if (p) p->reg = pos;
    }

    const jsonx::Value& map = actionsCfg.get("map");
    if (!map.isObject()) return;

    for (const auto& kv : map.members()) {
        ActionSpec* s = Mutable(kv.first);
        if (!s) continue;
        const jsonx::Value& e = kv.second;
        if (e.isString()) {
            // Shorthand: "OUT1_ON": "0014:0001" (register:value, both hex literals)
            const std::string text = e.asString();
            const size_t colon = text.find(':');
            if (colon != std::string::npos) {
                s->reg = text.substr(0, colon);
                unsigned int v = 0;
                omron::ParseWord(text.substr(colon + 1), v);
                s->value = v;
                s->kind = ActionKind::Word;
            }
            continue;
        }
        if (!e.isObject()) continue;

        const std::string reg = e.get("register").asString(e.get("reg").asString(""));
        if (!reg.empty()) s->reg = reg;
        if (e.has("value")) {
            const jsonx::Value& v = e.get("value");
            unsigned int w = 0;
            if (v.isString()) {
                if (omron::ParseWord(v.asString(), w)) s->value = w;
            } else {
                s->value = static_cast<unsigned int>(v.asInt(0)) & 0xFFFF;
            }
        }
        if (e.has("count")) s->count = static_cast<unsigned int>(e.get("count").asInt(s->count));
        const std::string desc = e.get("desc").asString("");
        if (!desc.empty()) s->desc = desc;
        const std::string kind = e.get("kind").asString("");
        if (!kind.empty()) {
            const std::string k = Upper(kind);
            if (k == "LOCAL") s->kind = ActionKind::Local;
            else if (k == "BATCH") s->kind = ActionKind::Batch;
            else s->kind = ActionKind::Word;
        }
    }
}

ActionSpec* ActionMap::Mutable(const std::string& name) {
    const std::string want = Upper(name);
    for (auto& s : specs_) {
        if (Upper(s.name) == want) return &s;
    }
    // Unknown name in config: append it (allows adding new actions without a rebuild).
    ActionSpec s;
    s.name = name;
    s.kind = ActionKind::Word;
    s.reg.clear();
    s.desc = "custom action";
    specs_.push_back(s);
    return &specs_.back();
}

const ActionSpec* ActionMap::Find(const std::string& name) const {
    const std::string want = Upper(name);
    for (const auto& s : specs_) {
        if (Upper(s.name) == want) return &s;
    }
    return nullptr;
}

std::vector<const ActionSpec*> ActionMap::All() const {
    std::vector<const ActionSpec*> out;
    out.reserve(specs_.size());
    for (const auto& s : specs_) out.push_back(&s);
    return out;
}

jsonx::Value ActionMap::Catalog() const {
    jsonx::Value arr = jsonx::Value::MakeArray();
    for (const auto& s : specs_) {
        jsonx::Value e = jsonx::Value::MakeObject();
        e.set("name", s.name);
        e.set("kind", ActionKindName(s.kind));
        e.set("register", s.reg);
        if (s.kind == ActionKind::Word) e.set("value", omron::FormatWord(s.value));
        if (s.kind == ActionKind::Batch) e.set("count", static_cast<int>(s.count));
        e.set("desc", s.desc);
        arr.push(e);
    }
    return arr;
}

} // namespace business
