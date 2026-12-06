// CommonLib.dll exports: thin, typed façade over CoreEngine.
// No IPC, no topics - the UI calls these functions in-process.
#define COMMONLIB_EXPORTS 1
#include "core_api.h"
#include "core_engine.h"
#include "../report/report_build.h"
#include "../util/json_min.h"
#include <windows.h>
#include <cstdio>
#include <cstring>
#include <string>
#include <utility>
#include <vector>

namespace {

std::string g_lastError = "not started";

// Folder of this DLL (the WPF client's output dir), where config\ lives.
// Same lookup the engine uses: handle by module name, so it also works when the
// DLL is loaded by a host exe living somewhere else.
std::string DllDir() {
    wchar_t buf[MAX_PATH] = {0};
    HMODULE self = GetModuleHandleW(L"CommonLib.dll");
    if (!self) self = GetModuleHandleW(nullptr);
    GetModuleFileNameW(self, buf, MAX_PATH);
    const int n = WideCharToMultiByte(CP_UTF8, 0, buf, -1, nullptr, 0, nullptr, nullptr);
    std::string path(static_cast<size_t>(n > 0 ? n - 1 : 0), '\0');
    if (n > 0) WideCharToMultiByte(CP_UTF8, 0, buf, -1, &path[0], n, nullptr, nullptr);
    const size_t slash = path.find_last_of("\\/");
    return slash == std::string::npos ? std::string(".") : path.substr(0, slash);
}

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

int Core_GetConfig(char* outJson, int outCap) {
    return WriteOut(CoreEngine::Instance().ConfigJson(), outJson, outCap);
}

int Core_GetLogs(long long sinceId, char* outJson, int outCap) {
    return WriteOut(CoreEngine::Instance().LogsJson(sinceId), outJson, outCap);
}

int Core_GetIni(char* outJson, int outCap) {
    if (!CoreEngine::Instance().Running()) return Fail(1, "engine is not running (call Core_Start first)", outJson, outCap);
    return WriteOut(CoreEngine::Instance().IniJson(), outJson, outCap);
}

int Core_GetTrend(const char* source, char* outJson, int outCap) {
    if (!CoreEngine::Instance().Running()) return Fail(1, "engine is not running (call Core_Start first)", outJson, outCap);
    return WriteOut(CoreEngine::Instance().TrendJson(source ? source : "history"), outJson, outCap);
}

int Core_GetTrendFile(const wchar_t* filePath, char* outJson, int outCap) {
    if (!CoreEngine::Instance().Running()) return Fail(1, "engine is not running (call Core_Start first)", outJson, outCap);
    if (!filePath || !*filePath) return Fail(3, "file path is empty", outJson, outCap);
    const std::string json = CoreEngine::Instance().TrendFileJson(filePath);
    if (json.empty()) {
        return Fail(3, "selected CSV is unsupported or contains fewer than two valid samples", outJson, outCap);
    }
    return WriteOut(json, outJson, outCap);
}

int Core_Action(const char* act, const char* argsJson, char* outJson, int outCap) {
    if (!act || !*act) return Fail(3, "action name is empty", outJson, outCap);
    return WriteOut(CoreEngine::Instance().Call(BuildActRequest(act, argsJson, nullptr)), outJson, outCap);
}

int Core_StartTest(char* outJson, int outCap) {
    return WriteOut(CoreEngine::Instance().Call("{\"cmd\":\"act\",\"act\":\"START_TEST\"}"), outJson, outCap);
}

int Core_StopTest(char* outJson, int outCap) {
    return WriteOut(CoreEngine::Instance().Call("{\"cmd\":\"act\",\"act\":\"STOP_TEST\"}"), outJson, outCap);
}

int Core_SendPosition(const char* valuesJson, char* outJson, int outCap) {
    if (!valuesJson || !*valuesJson) return Fail(3, "values JSON is empty", outJson, outCap);
    const std::string extra = "\"values\":" + std::string(valuesJson);
    const std::string req = BuildActRequest("SEND_POSITION", nullptr, extra.c_str());
    return WriteOut(CoreEngine::Instance().Call(req), outJson, outCap);
}

int Core_SaveIni(const char* keysJson, char* outJson, int outCap) {
    if (!keysJson || !*keysJson) return Fail(3, "keys JSON is empty", outJson, outCap);
    jsonx::Value doc;
    std::string perr;
    if (!jsonx::parse(std::string(keysJson), doc, &perr) || !doc.isObject()) {
        return Fail(3, "Core_SaveIni: bad JSON (" + perr + ")", outJson, outCap);
    }
    std::vector<std::pair<std::string, std::string>> kvs;
    for (const auto& kv : doc.members()) {
        if (kv.second.isNull()) continue;
        std::string v;
        if (kv.second.isNumber()) {
            char buf[32];
            const double d = kv.second.asDouble(0.0);
            if (d == static_cast<double>(static_cast<long long>(d)))
                std::snprintf(buf, sizeof(buf), "%lld", static_cast<long long>(d));
            else
                std::snprintf(buf, sizeof(buf), "%g", d);
            v = buf;
        } else {
            v = kv.second.asString("");
        }
        if (kv.first.empty() || v.empty()) continue;
        kvs.emplace_back(kv.first, v);
    }
    if (kvs.empty()) return Fail(3, "Core_SaveIni: no valid key/value pairs", outJson, outCap);

    std::string err;
    if (!CoreEngine::Instance().SaveIniValues(kvs, err)) {
        return Fail(4, "Core_SaveIni: " + err, outJson, outCap);
    }
    const std::string json = "{\"ok\":true,\"data\":{\"saved\":" + std::to_string(kvs.size()) +
                             ",\"detail\":\"IniSetting.ini updated\"}}";
    return WriteOut(json, outJson, outCap);
}

int Core_StartReport(char* outJson, int outCap) {
    if (!CoreEngine::Instance().Running()) return Fail(1, "engine is not running (call Core_Start first)", outJson, outCap);
    DetectFlow& flow = CoreEngine::Instance().Flow();
    const std::string path = flow.StartReportCsv();
    if (path.empty()) {
        return Fail(4, "Core_StartReport: cannot create the report CSV (check <bin>\\Engine\\data)", outJson, outCap);
    }
    const std::string json = "{\"ok\":true,\"data\":{\"path\":\"" + jsonx::escapeString(path, true) + "\",\"active\":true}}";
    return WriteOut(json, outJson, outCap);
}

int Core_StopReport(char* outJson, int outCap) {
    if (!CoreEngine::Instance().Running()) return Fail(1, "engine is not running (call Core_Start first)", outJson, outCap);
    DetectFlow& flow = CoreEngine::Instance().Flow();
    const std::string path = flow.StopReportCsv();
    const std::string json = "{\"ok\":true,\"data\":{\"path\":\"" + jsonx::escapeString(path, true) + "\",\"active\":false}}";
    return WriteOut(json, outJson, outCap);
}

int Core_SetReportStage(int stage, char* outJson, int outCap) {
    if (!CoreEngine::Instance().Running()) return Fail(1, "engine is not running (call Core_Start first)", outJson, outCap);
    CoreEngine::Instance().Flow().SetReportStage(stage);
    const std::string json = "{\"ok\":true,\"data\":{\"stage\":" + std::to_string(stage) + "}}";
    return WriteOut(json, outJson, outCap);
}

int Core_MakeReport(const char* csvPath, char* outJson, int outCap) {
    try {
        std::string written, err;
        const int rc = report::BuildExcel(DllDir(), csvPath ? csvPath : "", "", "", written, err);
        if (rc != 0) {
            return Fail(4, "Core_MakeReport: " + err, outJson, outCap);
        }
        const std::string json = "{\"ok\":true,\"data\":{\"path\":\"" + jsonx::escapeString(written, true) + "\"}}";
        return WriteOut(json, outJson, outCap);
    } catch (const std::exception& e) {
        return Fail(4, std::string("Core_MakeReport exception: ") + e.what(), outJson, outCap);
    } catch (...) {
        return Fail(4, "Core_MakeReport unknown exception", outJson, outCap);
    }
}

// ---- 自动化流程 ----
int Core_AutoStart(const char* flowId, char* outJson, int outCap) {
    if (!flowId || !*flowId) return Fail(3, "flow id is empty", outJson, outCap);
    if (!CoreEngine::Instance().Running()) return Fail(1, "engine is not running (call Core_Start first)", outJson, outCap);
    std::string err;
    if (!CoreEngine::Instance().StartAutoFlow(flowId, err)) {
        // 5 = 设备忙：界面上只显示这一句，不显示具体步数
        return Fail(err == "设备忙" ? 5 : 4, "Core_AutoStart: " + err, outJson, outCap);
    }
    const std::string json = "{\"ok\":true,\"data\":{\"flowId\":\"" + jsonx::escapeString(flowId, true) + "\"}}";
    return WriteOut(json, outJson, outCap);
}

void Core_AutoStop(void) { CoreEngine::Instance().StopAutoFlow(); }

int Core_AutoReload(char* outJson, int outCap) {
    std::string err;
    if (!CoreEngine::Instance().ReloadAutoCatalog(err)) {
        return Fail(4, "Core_AutoReload: " + err, outJson, outCap);
    }
    return WriteOut("{\"ok\":true}", outJson, outCap);
}

int Core_AutoState(char* outJson, int outCap) {
    return WriteOut(CoreEngine::Instance().AutoState().dump(false, true), outJson, outCap);
}

} // extern "C"