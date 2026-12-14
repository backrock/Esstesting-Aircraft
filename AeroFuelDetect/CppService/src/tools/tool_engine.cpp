// tools/tool_engine.cpp — 引擎本身（自检/快照/曲线/浸泡/自动化/ini/诊断）的测试入口。
#include "tools/tools.h"

namespace afd {
int RunDiag(const std::string& cfgHint) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadBundleRoot(cfgHint, root, cfgPath, std::cout)) return 2;
    std::cout << "exe dir    : " << ExeDir() << "\n";
    std::cout << "config     : " << cfgPath << "\n";
    std::cout << "log dir    : " << util::EngineLogDir()
              << "  (log.max_mb=" << root.get("log").get("max_mb").asDouble(20.0)
              << ", 旧日志不自动删除)\n";
    std::cout << "data dir   : " << util::EngineDataDir() << "  (C++ 不写任何 CSV)\n";
    std::cout << "trace_frames: " << (root.get("trace_frames").asBool(false) ? "on (verbose)" : "off") << "\n";
    const jsonx::Value& plc = root.get("plc");
    std::cout << "plc        : " << plc.get("port").asString("COM2") << " "
              << plc.get("baud").asInt(38400) << "-" << plc.get("data_bits").asInt(7)
              << plc.get("parity").asString("E") << plc.get("stop_bits").asInt(2)
              << " unit=" << omron::kPlcUnit << " (hardcoded)"
              << " enc=hex (hardcoded)\n";
    const jsonx::Value& mb = root.get("modbus_tcp");
    std::cout << "modbus_tcp : " << (mb.get("enabled").asBool(false) ? "on" : "off")
              << " t1_from_pt100=" << (mb.get("t1_from_pt100").asBool(false) ? "1" : "0") << "\n";
    for (size_t i = 0; i < mb.get("devices").size(); ++i) {
        const jsonx::Value& d = mb.get("devices").at(i);
        std::cout << "  - " << d.get("key").asString("?") << " " << d.get("ip").asString("")
                  << ":" << d.get("port").asInt(502) << " fc" << d.get("function").asInt(4)
                  << " start=" << d.get("start").asInt(0) << " count=" << d.get("count").asInt(0) << "\n";
    }
    std::cout << "com ports  : " << platform::EnumeratePorts() << "\n";

    // File inventory so "the log is 300 MB" is answered with numbers, not guesses.
    // util::ListDirUtf8: std::filesystem here would report 0 files under 燃油检测.
    for (const std::string dir : {ExeDir() + "\\logs", ExeDir() + "\\data"}) {
        long long total = 0;
        int n = 0;
        for (const auto& f : util::ListDirUtf8(dir)) {
            const long long sz = util::FileSizeUtf8(f);
            if (sz < 0) continue;
            total += sz;
            ++n;
        }
        std::cout << "files      : " << dir << " -> " << n << " file(s), "
                  << (total / 1048576.0) << " MB\n";
    }
    return 0;
}
// ---- 引擎 test main ----
int TestMainEngine(const ToolCtx& c) {
    const auto& args = c.args;
    const std::string& arg1 = c.arg1;
    const std::string& cfgPath = c.cfgPath;
    if (arg1 == "--frames") {
        ::PrintFrameCookbook(cfgPath);
        return 0;
    }
    if (arg1 == "--selftest") {
        return ::RunSelfTest(cfgPath);
    }
    if (arg1 == "--soak") {
        int minutes = 5;
        std::string opt;
        if (OptValue(args, "--minutes", opt)) minutes = ParseIntOr(opt, 5);
        if (minutes <= 0) minutes = 1;
        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        std::cout << "soak (read-only acquisition) " << minutes << " min; no file is written\n";
        for (int m = 0; m < minutes; ++m) {
            Sleep(60000);
            char buf[8192] = {0};
            if (Core_GetSnapshot(buf, static_cast<int>(sizeof(buf))) != 0) continue;
            jsonx::Value snap;
            if (!jsonx::parse(buf, snap)) continue;
            // 快照 data 是数组（一次取走全部待取帧），诊断只关心最新那一帧。
            const jsonx::Value& data = snap.get("data");
            if (!data.isArray() || data.size() == 0) continue;
            const jsonx::Value& one = data.at(data.size() - 1);
            std::printf("[%2d/%2d min] t1=%7.2f t2=%7.2f p=%7.2f f=%8.2f\n",
                        m + 1, minutes,
                        one.get("t1").asDouble(), one.get("t2").asDouble(),
                        one.get("pressure").asDouble(), one.get("flow").asDouble());
            std::fflush(stdout);
        }
        CoreEngine::Instance().Stop();
        return 0;
    }
    if (arg1 == "--diag") {
        return RunDiag(cfgPath);
    }
    if (arg1 == "--snapshot") {
        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        Sleep(1200);
        std::cout << CoreEngine::Instance().SnapshotJson() << "\n";
        CoreEngine::Instance().Stop();
        return 0;
    }
    if (arg1 == "--position-default") {
        std::cerr << "SEND_POSITION needs the 8 explicit words now; the ini fallback is gone "
                     "(coordinates are owned by the UI).\n";
        return 2;
    }
    return kNotMine;
}

} // namespace afd