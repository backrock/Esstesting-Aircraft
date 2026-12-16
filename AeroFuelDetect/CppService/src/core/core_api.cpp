// CommonLib.dll exports: thin, typed façade over CoreEngine.
// No IPC, no topics - the UI calls these functions in-process.
#define COMMONLIB_EXPORTS 1
#include "core_api.h"
#include "core_engine.h"
#include "business/result_table.h"
#include "../util/json_min.h"
#include <cstring>
#include <string>
#include <vector>

namespace {

std::string g_lastError = "not started";

int WriteOut(const std::string& json, char* out, int cap) {
    if (!out || cap <= 1) {
        g_lastError = "output buffer is null or too small";
        return 3;
    }
    if (static_cast<int>(json.size()) >= cap) {
        out[0] = '\0';
        g_lastError = "output buffer too small (" + std::to_string(json.size()) + " bytes needed)";
        return 2;
    }
    std::memcpy(out, json.data(), json.size());
    out[json.size()] = '\0';
    return 0;
}

// 统一错误码名字（与 core_api.h 的注释表一一对应），同时写进 JSON 的 code 字段。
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

// 失败统一出口：设置 LastError，并在缓冲区放得下时写 {"ok":false,"code","message"}。
int Fail(int rc, const std::string& message, char* out, int cap) {
    g_lastError = message;
    if (out && cap > 1) {
        const std::string json = "{\"ok\":false,\"code\":\"" + std::string(CodeName(rc)) +
                                 "\",\"message\":\"" + jsonx::escapeString(message, true) + "\"}";
        if (static_cast<int>(json.size()) < cap) {
            std::memcpy(out, json.data(), json.size());
            out[json.size()] = '\0';
        } else {
            out[0] = '\0';
        }
    }
    return rc;
}

std::string BuildActRequest(const char* act, const char* argsJson, const char* extraPrefix) {
    std::string req = "{\"cmd\":\"act\",\"act\":\"";
    req += act ? act : "";
    req += "\"";
    if (extraPrefix && *extraPrefix) req += std::string(",") + extraPrefix;
    if (argsJson && *argsJson) {
        std::string a(argsJson);
        // Trim whitespace, then splice the object body without re-parsing it.
        while (!a.empty() && (a.front() == ' ' || a.front() == '\t')) a.erase(a.begin());
        while (!a.empty() && (a.back() == ' ' || a.back() == '\n' || a.back() == '\r')) a.pop_back();
        if (a.size() >= 2 && a.front() == '{' && a.back() == '}') {
            const std::string body = a.substr(1, a.size() - 2);
            if (!body.empty()) req += std::string(",") + body;
        }
    }
    req += "}";
    return req;
}

} // namespace

extern "C" {

int Core_Start(const char* cfgPath) {
    std::string err;
    if (CoreEngine::Instance().Start(cfgPath ? cfgPath : "", err)) {
        g_lastError.clear();
        return 0;
    }
    g_lastError = err;
    return 1;
}

void Core_Stop(void) { CoreEngine::Instance().Stop(); }

int Core_IsRunning(void) { return CoreEngine::Instance().Running() ? 1 : 0; }

const char* Core_LastError(void) { return g_lastError.c_str(); }

int Core_GetSnapshot(char* outJson, int outCap) {
    return WriteOut(CoreEngine::Instance().SnapshotJson(), outJson, outCap);
}

int Core_GetState(char* outJson, int outCap) {
    return WriteOut(CoreEngine::Instance().StateJson(), outJson, outCap);
}

int Core_GetLogs(long long sinceId, char* outJson, int outCap) {
    return WriteOut(CoreEngine::Instance().LogsJson(sinceId), outJson, outCap);
}

int Core_ArRead(const char* mode, char* outJson, int outCap) {
    const std::string m = (mode && *mode) ? mode : "once";
    if (m != "once" && m != "start" && m != "stop")
        return Fail(3, "mode must be once / start / stop", outJson, outCap);
    const std::string req = "{\"cmd\":\"ar_read\",\"mode\":\"" + m + "\"}";
    return WriteOut(CoreEngine::Instance().Call(req), outJson, outCap);
}

int Core_Action(const char* act, const char* argsJson, char* outJson, int outCap) {
    if (!act || !*act) return Fail(3, "action name is empty", outJson, outCap);
    return WriteOut(CoreEngine::Instance().Call(BuildActRequest(act, argsJson, nullptr)), outJson, outCap);
}

// ----------------------------------------------------------------------------
// 提交路径：投递即返回；结果按 token 从槽里取。
// ----------------------------------------------------------------------------
long long Core_Submit(const char* act, const char* argsJson) {
    if (!act || !*act) { g_lastError = "action name is empty"; return 0; }
    const std::string req = BuildActRequest(act, argsJson, nullptr);
    const unsigned int token = CoreEngine::Instance().Submit(req);
    if (token == 0) {
        g_lastError = "submit rejected (engine stopped, slot table full or queue full)";
        return 0;
    }
    g_lastError.clear();
    return static_cast<long long>(token);
}

int Core_TakeResult(unsigned int token, char* outJson, int outCap) {
    std::string json;
    const int rc = ResultTable::Instance().Take(token, json);
    if (rc != 0) return rc;              // 1 = 还没好；2 = 失效
    return WriteOut(json, outJson, outCap);
}

int Core_AbandonResult(unsigned int token) {
    ResultTable::Instance().Abandon(token, "abandoned by waiter");
    return 0;
}

} // extern "C"