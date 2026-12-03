#pragma once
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

struct ActionSpec {
    std::string name;           // stable identifier used on the wire, e.g. "OUT1_ON"
    ActionKind kind = ActionKind::Word;
    std::string reg;            // D offset literal, e.g. "0014" (hex when address_encoding=hex)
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
