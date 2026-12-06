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
    std::cout << "data dir   : " << util::EngineDataDir()
              << "  (csv.max_mb=" << root.get("csv").get("max_mb").asDouble(50.0)
              << ", 旧 CSV 不自动删除)\n";
    std::cout << "trace_frames: " << (root.get("trace_frames").asBool(false) ? "on (verbose)" : "off") << "\n";
    const jsonx::Value& plc = root.get("plc");
    std::cout << "plc        : " << plc.get("port").asString("COM2") << " "
              << plc.get("baud").asInt(38400) << "-" << plc.get("data_bits").asInt(7)
              << plc.get("parity").asString("E") << plc.get("stop_bits").asInt(2)
              << " unit=" << plc.get("unit").asInt(0)
              << " enc=" << plc.get("address_encoding").asString("hex") << "\n";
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

    const std::string ini = ExeDir() + "\\Engine\\config\\IniSetting.ini";
    std::map<std::string, std::string> kv;
    std::string ierr;
    std::cout << "ini        : " << ini << " -> "
              << (util::LoadIni(ini, kv, &ierr) ? (std::to_string(kv.size()) + " keys") : ierr) << "\n";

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
    if (arg1 == "--trend") {
        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        const std::string json = CoreEngine::Instance().TrendJson("history");
        // Print a summary, not the whole 2 MB payload.
        jsonx::Value root;
        if (jsonx::parse(json, root)) {
            const jsonx::Value& data = root.get("data");
            std::cout << "source=" << data.get("source").asString()
                      << " count=" << data.get("count").asInt()
                      << " file=" << data.get("file").asString() << "\n";
            const jsonx::Value& pts = data.get("points");
            const size_t n = pts.size();
            if (n > 0) {
                const size_t marks[3] = {0, n / 2, n - 1};
                for (size_t k = 0; k < 3; ++k) {
                    const jsonx::Value& p = pts.at(marks[k]);
                    std::printf("  t=%7.1f p=%7.3f bar ti=%8.1f C f=%6.2f L/min\n",
                                p.get("t").asDouble(), p.get("p").asDouble(),
                                p.get("ti").asDouble(), p.get("f").asDouble());
                }
            }
        }
        CoreEngine::Instance().Stop();
        return 0;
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
        std::cout << "soak (read-only acquisition) " << minutes << " min; CSV rolls at csv.max_mb\n";
        for (int m = 0; m < minutes; ++m) {
            Sleep(60000);
            char buf[8192] = {0};
            if (Core_GetSnapshot(buf, static_cast<int>(sizeof(buf))) != 0) continue;
            jsonx::Value snap;
            if (!jsonx::parse(buf, snap)) continue;
            std::printf("[%2d/%2d min] t1=%7.2f t2=%7.2f p=%7.2f f=%8.2f\n",
                        m + 1, minutes,
                        snap.get("t1").asDouble(), snap.get("t2").asDouble(),
                        snap.get("pressure").asDouble(), snap.get("flow").asDouble());
            std::fflush(stdout);
        }
        CoreEngine::Instance().Stop();
        return 0;
    }
    if (arg1 == "--auto-flows") {
        // 只列流程表，不跑：确认 config\auto_flows.json 被正确加载（现场排查第一条命令）
        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        std::cout << CoreEngine::Instance().AutoState().dump(true, true) << "\n";
        CoreEngine::Instance().Stop();
        return 0;
    }
    if (arg1 == "--auto") {
        std::string id;
        if (args.size() >= 2 && args[1].rfind("--", 0) != 0) id = args[1];
        if (id.empty()) {
            std::cerr << "usage: CppService --auto <FLOW_ID> [--seconds N]\n"
                         "       FLOW_ID: MAIN / TEMP_CAL / HEATFLUX_CAL / HEAT_CAL / SAMPLE_TEST\n"
                         "       Ctrl+C = 外部强制停止（与界面停止按钮同一条路径）\n";
            return 3;
        }
        int capSec = 0;
        std::string opt;
        if (OptValue(args, "--seconds", opt)) capSec = ParseIntOr(opt, 0);

        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        if (!CoreEngine::Instance().StartAutoFlow(id, err)) {
            std::cerr << "auto start failed: " << err << "\n";
            CoreEngine::Instance().Stop();
            return 4;
        }
        g_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        SetConsoleCtrlHandler(ConsoleCtrlHandler, TRUE);

        std::cout << "auto flow " << id << " started; Ctrl+C stops it (same path as the UI button)\n";
        const DWORD t0 = GetTickCount();
        bool stopSent = false;
        for (;;) {
            Sleep(500);
            const jsonx::Value st = CoreEngine::Instance().AutoState();
            const jsonx::Value run = st.get("run");
            const std::string phase = run.get("phase").asString("Idle");
            std::printf("[auto] %-9s %2lld/%-2lld %-40s elapsed=%lldms %s\n",
                        phase.c_str(), static_cast<long long>(run.get("step").asInt(0)),
                        static_cast<long long>(run.get("stepCount").asInt(0)),
                        run.get("stepName").asString("").c_str(),
                        static_cast<long long>(run.get("elapsedMs").asDouble(0.0)),
                        run.get("reason").asString("").c_str());
            std::fflush(stdout);

            const bool ctrl = g_stopEvent && WaitForSingleObject(g_stopEvent, 0) == WAIT_OBJECT_0;
            const bool capped = capSec > 0 && static_cast<int>(GetTickCount() - t0) > capSec * 1000;
            if ((ctrl || capped) && !stopSent) {
                std::cout << (ctrl ? "Ctrl+C -> " : "--seconds reached -> ") << "requesting stop\n";
                CoreEngine::Instance().StopAutoFlow();
                stopSent = true;
            }
            if (phase == "Done" || phase == "Stopped" || phase == "FatalStop") break;
            if (phase == "Idle" && !st.get("busy").asBool(false)) break;
        }
        CoreEngine::Instance().Stop();
        if (g_stopEvent) CloseHandle(g_stopEvent);
        g_stopEvent = nullptr;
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
    if (arg1 == "--ini") {
        const std::string ini = ExeDir() + "\\Engine\\config\\IniSetting.ini";
        std::map<std::string, std::string> kv;
        std::string err;
        if (!util::LoadIni(ini, kv, &err)) {
            std::cerr << err << "\n";
            return 2;
        }
        std::cout << "ini: " << ini << "\nkeys=" << kv.size() << "\n";
        for (const char* k : {"CANSHUA2", "CANSHUA8", "CANSHUA12", "CANSHUA14", "CANSHUA15",
                              "SCANSHUC10", "SCANSHUC11", "SCANSHUC18", "SCANSHUC21",
                              "BTextBox2", "BTextBox4", "BTextBox5", "BTextBox7"}) {
            auto it = kv.find(k);
            std::cout << "  " << k << " = " << (it == kv.end() ? "<missing>" : it->second) << "\n";
        }
        return 0;
    }
    if (arg1 == "--position-default") {
        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        char buf[4096] = {0};
        const int rc = Core_SendPosition("[]", buf, static_cast<int>(sizeof(buf)));
        std::cout << "rc=" << rc << " " << buf << "\n";
        CoreEngine::Instance().Stop();
        return 0;
    }
    return kNotMine;
}

} // namespace afd