#pragma once
// ============================================================================
// 命名动作表——全工程唯一知道"指令字（DM 地址）"的地方
// ----------------------------------------------------------------------------
// WPF 侧禁止自己拼报文、禁止出现 D0014 这类字面量。界面只发动作名
// （如 "OUT1_ON"）+ 操作员输入的数值，寄存器地址、写入值、帧结构、
// 副作用全部在 C++ 服务这边定义。这样换 PLC 程序或改指令只需要改一处。
//
// 三类动作：
//   Local ：不写 PLC，只在服务端做业务（开始/停止记录、流程推进）
//   Word  ：单字写（一条指令一个值）
//   Batch ：从同一地址起连续多字写（如 8 个坐标字 D006E~D0075）
//
// 默认值照抄旧 VB/C# 界面的行为；service.json 的 actions.map 可以逐条覆盖，
// 现场改动作不必重新编译。新增动作必须同步登记到 write_guard 白名单。
// ============================================================================
// Named action table: the ONLY place that knows D-register addresses.
//
// The WPF layer must never build a wire payload. It only sends an action name
// (e.g. "OUT1_ON") plus operator-entered data; everything about registers,
// values, frame layout and side effects lives here in the service.
//
// Defaults mirror the original VB/C# UI behaviour; every entry can be overridden
// from service.json ("actions": { "map": { "NAME": { ... } } }) without a rebuild.
#include <string>
#include <vector>
#include "util/json_min.h"

namespace business {

enum class ActionKind {
    Local = 0,   // no PLC write, service-side business only (start/stop session, sequence)
    Word = 1,    // single D-register write
    Batch = 2    // multi-word write starting at one D address
};

// 一条动作的定义。reg 是 4 位 16 进制指令字（"0014"），value 是写入值（同样按 16 进制）。
struct ActionSpec {
    std::string name;           // stable identifier used on the wire, e.g. "OUT1_ON"
    ActionKind kind = ActionKind::Word;
    std::string reg;            // D offset literal, e.g. "0014" (always hex, omron::kPlcEncoding)
    unsigned int value = 0;     // for ActionKind::Word
    unsigned int count = 8;     // for ActionKind::Batch
    std::string desc;           // short description echoed to the UI catalog
};

class ActionMap {
public:
    ActionMap();

    // Restores the built-in table (original UI behaviour).
    void LoadDefaults();

    // Overrides defaults from the "actions" object of service.json.
    //   { "position_start": "006E",
    //     "map": { "OUT1_ON": { "register": "0014", "value": "0001", "desc": "..." } } }
    void Override(const jsonx::Value& actionsCfg);

    const ActionSpec* Find(const std::string& name) const;   // case-insensitive
    std::vector<const ActionSpec*> All() const;

    // Default start address for the position batch (already in the UI's hands).
    const std::string& PositionStart() const { return positionStart_; }
    void SetPositionStart(const std::string& s) { positionStart_ = s; }

    // JSON array of { name, kind, register, value, count, desc } for the UI.
    jsonx::Value Catalog() const;

private:
    ActionSpec* Mutable(const std::string& name);
    std::vector<ActionSpec> specs_;
    std::string positionStart_ = "006E";
};

const char* ActionKindName(ActionKind k);

} // namespace business
