// tools/tool_device.cpp — 会真的动机构的单帧命令（--io-on / --io-off / --act）。
#include "tools/tools.h"

namespace afd {

// ---- 设备动作 test main：写帧永不自动成对，一条命令一帧 ----
int TestMainDevice(const ToolCtx& c) {
    const auto& args = c.args;
    const std::string& arg1 = c.arg1;
    const std::string& cfgPath = c.cfgPath;
    auto resolveAct = [](const std::string& in, const char* suffix) -> std::string {
        const std::string s = suffix;   // "_ON" / "_OFF"
        if (in.size() > s.size() && in.compare(in.size() - s.size(), s.size(), s) == 0) return in;
        return in + s;
    };
    if (arg1 == "--io-on" || arg1 == "--io-off") {
        const bool wantOn = (arg1 == "--io-on");
        if (args.size() < 2 || args[1].rfind("--", 0) == 0) {
            std::cerr << arg1 << " needs a device name, e.g.\n"
                         "  CppService --io-on  OUT1  --yes\n"
                         "  CppService --io-off OUT1  --yes\n"
                         "（也可以写全名：--io-on OUT1_ON）\n"
                         "一次只发一帧，发完就退出；ON 与 OFF 不自动成对。\n";
            return 2;
        }
        const std::string name = resolveAct(args[1], wantOn ? "_ON" : "_OFF");
        if (!HasFlag(args, "--yes")) {
            std::cerr << "refused: 这条会真的动机构，需要 --yes 明确确认\n"
                      << "  would send one frame: " << name << "\n";
            return 2;
        }
        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        char buf[4096] = {0};
        std::cout << "io " << (wantOn ? "ON " : "OFF") << ": " << name << "  (单帧，执行后退出)\n";
        const int rc = Core_Action(name.c_str(), "{}", buf, static_cast<int>(sizeof(buf)));
        std::cout << "  rc=" << rc << " " << buf << "\n";
        // Core_Action 的返回值只表示"调用走通"；写帧成败看 data.ok。
        // action_code 是旧协议的动作号（word=4 / batch=19），不是返回码，别拿它判成功。
        bool wrote = false;
        int actionCode = -1;
        std::string detail;
        {
            jsonx::Value v;
            if (jsonx::parse(buf, v)) {
                const jsonx::Value& d = v.get("data");
                wrote = d.get("ok").asBool(false);
                actionCode = static_cast<int>(d.get("action_code").asInt(-1));
                detail = d.get("detail").asString("");
            }
        }
        std::cout << "  verdict: " << (wrote ? "写帧成功" : "写帧失败")
                  << "（ok=" << (wrote ? "true" : "false") << ", action_code=" << actionCode
                  << (detail.empty() ? "" : ", detail=" + detail) << "）\n";
        if (wantOn) std::cout << "manual stop: CppService --io-off " << args[1] << " --yes\n";
        else        std::cout << "manual redo: CppService --io-on  " << args[1] << " --yes\n";
        std::cout << "（程序不会替你发另一半，ON/OFF 一律人工分两条敲）\n";
        CoreEngine::Instance().Stop();
        return wrote ? 0 : 4;
    }
    if (arg1 == "--act") {
        std::string name;
        std::string argsJson = "{}";
        std::string opt;
        if (args.size() >= 2 && args[1].rfind("--", 0) != 0) name = args[1];
        if (OptValue(args, "--args", opt)) argsJson = opt;
        if (name.empty()) {
            std::cerr << "--act needs an action name, e.g. --act OUT1_ON\n"
                         "stop it with: --act OUT1_OFF\n";
            return 2;
        }
        std::cout << "action   : " << name << " (ONCE, this command exits after one frame)\n";
        std::cout << "stop with: CppService --act " << PairedStopAct(name) << "\n";
        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        char buf[4096] = {0};
        const int rc = Core_Action(name.c_str(), argsJson.c_str(), buf, static_cast<int>(sizeof(buf)));
        std::cout << "rc=" << rc << " " << buf << "\n";
        CoreEngine::Instance().Stop();
        return rc == 0 ? 0 : 4;
    }
    return kNotMine;
}

} // namespace afd