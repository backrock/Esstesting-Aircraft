#pragma once
#include <functional>
#include <string>
#include "util/json_min.h"

// WPF <-> CppService link is a DIRECT CALL, not a publish/subscribe bus.
//
//   WPF  --P/Invoke-->  CommonLib.dll
//   Core_GetSnapshot(buf, cap)  ->  CoreEngine::Call("{\"cmd\":\"snapshot\"}")
//                                 ->  CommandRouter::HandleRequest()   进程内直接分发
//   replies with exactly one line: {"ok":true,"data":{...}}
//
// One request -> one reply, all inside the caller's thread. No pipe, no topic ids,
// no subscribers and no unsolicited pushes.
namespace rpc {
constexpr const char* kPing     = "ping";     // liveness / handshake
constexpr const char* kSnapshot = "snapshot"; // last acquisition sample (no serial I/O)
constexpr const char* kState    = "state";    // run flags, action catalog, position start
constexpr const char* kConfig    = "config";   // global config (simulate/write_enabled/channels)
constexpr const char* kAct      = "act";      // {"cmd":"act","act":"OUT1_ON"}
constexpr const char* kLogs     = "logs";     // {"cmd":"logs","since":<cursor>}
constexpr const char* kWrite    = "write";    // {"cmd":"write","reg":"0014","value":"0001"}
constexpr const char* kBatch    = "batch";    // {"cmd":"batch","start":"006E","values":[...]}
} // namespace rpc

// A request line is a single-line JSON object terminated by LF. The reply uses the
// same framing: {"ok":true,"data":{...}} or {"ok":false,"error":"..."}.
struct IpcRequest {
    std::string cmd;
    jsonx::Value args;   // full request object, so handlers can read extra fields
};

// Request handler: raw request line in, serialised reply line out.
// A reply of "" means "no answer" (the server then writes a generic error).
using IpcRequestHandler = std::function<std::string(const std::string& requestLine)>;
