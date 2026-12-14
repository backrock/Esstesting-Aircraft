// tools/tool_modbus.cpp — Modbus TCP / PLC 只读扫描的测试入口。
#include "tools/tools.h"

namespace afd {
int ProbeModbus(const std::string& cfgHint) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadBundleRoot(cfgHint, root, cfgPath, std::cerr)) return 2;
    modbus::ModbusHub hub;
    std::string err;
    if (!hub.Init(root.get("modbus_tcp"), err)) {
        std::cerr << "modbus config: " << err << "\n";
        return 2;
    }
    std::cout << "config: " << cfgPath << "\n";
    for (const auto& d : hub.Devices()) {
        std::cout << modbus::Client::PreviewFrame(d.cfg.unit, d.cfg.function,
                                                static_cast<unsigned int>(d.cfg.start),
                                                static_cast<unsigned int>(d.cfg.count))
                  << "  " << d.cfg.key << " " << d.cfg.ip << ":" << d.cfg.port << "\n";
    }
    hub.PollOnce();
    std::cout << hub.Json() << "\n";
    const bool any = hub.AnyOnline();
    std::cout << "# modules online: " << (any ? "yes" : "no (全部无应答)") << "\n";
    return any ? 0 : 4;
}
int ProbePlcScan(const std::string& cfgHint, unsigned from, unsigned to, int timeoutMs) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    ProbeLog L;
    L.Open("probe_plcscan");
    omron::HostLinkConfig cfg = PlcHostCfg(root, timeoutMs);

    L.Emit("# PLC DM sweep (read only, blocks of 50)");
    L.Emit("# port   : " + platform::SerialPort::Describe(cfg.serial) +
           " unit=" + std::to_string(cfg.unit));
    L.Emit("# range  : DM" + std::to_string(from) + "..DM" + std::to_string(to));
    L.Emit("# note   : 帧内地址是 HEX，本表 DMdec 才是真实十进制地址");

    omron::HostLink link;
    std::string err;
    if (!link.Open(cfg, err)) {
        L.Emit("* OPEN FAILED: " + err);
        return 3;
    }

    unsigned nonzero = 0;
    unsigned blocksBad = 0;
    for (unsigned a = from; a < to; a += 50) {
        unsigned cnt = (to - a) > 50 ? 50u : (to - a);
        omron::HostLinkResult r = link.FinsRead(a, cnt);
        if (!r.ok) {
            ++blocksBad;
            L.Emit("! DM" + std::to_string(a) + " block failed: " + r.message +
                   " endcode=" + (r.endCode.empty() ? "<none>" : r.endCode));
            if (blocksBad >= 3) { L.Emit("# 连续 3 块失败，停止扫描（PLC 没接或参数不对）"); break; }
            continue;
        }
        for (size_t i = 0; i < link.LastWords().size(); ++i) {
            const unsigned w = link.LastWords()[i];
            if (w == 0) continue;
            ++nonzero;
            const unsigned dm = a + static_cast<unsigned>(i);
            char line[512];
            std::snprintf(line, sizeof(line),
                          "DM%-6u %04X %-6u | /100=%9.2f /10=%8.1f x0.1=%7.1f | %s",
                          dm, w & 0xFFFFu, w & 0xFFFFu,
                          (w & 0xFFFFu) / 100.0, (w & 0xFFFFu) / 10.0, (w & 0xFFFFu) / 10.0,
                          DmWordHint(dm).c_str());
            L.Emit(line);
        }
    }
    link.Close();
    L.Emit("");
    L.Emit("# non-zero words: " + std::to_string(nonzero) + ", failed blocks: " +
           std::to_string(blocksBad));
    L.Emit("# log saved: " + L.path);
    return (blocksBad == 0 && nonzero > 0) ? 0 : 4;
}

// ---------------------------------------------------------------------------
// 4. CIO bit sweep: the only way to see the burner's dry contacts (A-A output),
//    limits, valve read-backs. FINS area B0 = CIO word.
// ---------------------------------------------------------------------------
int ProbePlcIo(const std::string& cfgHint, unsigned from, unsigned to, int timeoutMs) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    ProbeLog L;
    L.Open("probe_plcio");
    omron::HostLinkConfig cfg = PlcHostCfg(root, timeoutMs);

    L.Emit("# PLC CIO sweep (read only, area B0 = CIO word, bits expanded)");
    L.Emit("# port   : " + platform::SerialPort::Describe(cfg.serial));
    L.Emit("# range  : CIO " + std::to_string(from) + ".." + std::to_string(to));
    L.Emit("# note   : 200~203 通常是内置模拟量输入；燃烧器 A-A 干接点若接进 PLC");
    L.Emit("#          就会在这里的某一位上，用 CX-Programmer 的 IO 表对照确认");

    omron::HostLink link;
    std::string err;
    if (!link.Open(cfg, err)) {
        L.Emit("* OPEN FAILED: " + err);
        return 3;
    }

    unsigned onBits = 0;
    unsigned blocksBad = 0;
    for (unsigned a = from; a < to; a += 50) {
        unsigned cnt = (to - a) > 50 ? 50u : (to - a);
        omron::HostLinkResult r = link.FinsReadArea(omron::kAreaCio, a, cnt);
        if (!r.ok) {
            ++blocksBad;
            L.Emit("! CIO" + std::to_string(a) + " block failed: " + r.message +
                   " endcode=" + (r.endCode.empty() ? "<none>" : r.endCode));
            if (blocksBad >= 3) { L.Emit("# 连续 3 块失败，停止扫描"); break; }
            continue;
        }
        for (size_t i = 0; i < link.LastWords().size(); ++i) {
            const unsigned w = link.LastWords()[i];
            if (w == 0) continue;
            for (int b = 0; b < 16; ++b) {
                if ((w & (1u << b)) == 0) continue;
                ++onBits;
                char line[128];
                std::snprintf(line, sizeof(line), "CIO %4u.%02d = ON   (word %04X)",
                              a + static_cast<unsigned>(i), b, w & 0xFFFFu);
                L.Emit(line);
            }
        }
    }
    link.Close();
    L.Emit("");
    L.Emit("# ON bits: " + std::to_string(onBits) + ", failed blocks: " + std::to_string(blocksBad));
    if (blocksBad > 0)
        L.Emit("# 大面积失败多半是 area code 不对（部分机型 CIO 用 0xB0 以外的编码），"
               "把这份日志发回来");
    L.Emit("# log saved: " + L.path);
    return blocksBad == 0 ? 0 : 4;
}
int ProbePlcAi(const std::string& cfgHint, int timeoutMs) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    ProbeLog L;
    L.Open("probe_plcai");
    omron::HostLinkConfig cfg = PlcHostCfg(root, timeoutMs);

    L.Emit("# built-in analog input read (CIO 200..215, read only)");
    L.Emit("# port   : " + platform::SerialPort::Describe(cfg.serial));

    omron::HostLink link;
    std::string err;
    if (!link.Open(cfg, err)) {
        L.Emit("* OPEN FAILED: " + err);
        return 3;
    }
    omron::HostLinkResult r = link.FinsReadArea(omron::kAreaCio, 200, 16);
    if (!r.ok) {
        L.Emit("* read failed: " + r.message + " endcode=" + (r.endCode.empty() ? "<none>" : r.endCode));
        link.Close();
        return 4;
    }
    L.Emit("word raw   | 0-10V@4000 | 4-20mA@4000 | 0-10V@4095");
    for (size_t i = 0; i < link.LastWords().size(); ++i) {
        const unsigned w = link.LastWords()[i] & 0xFFFFu;
        char line[160];
        std::snprintf(line, sizeof(line), "CIO%3zu %04X %5u | %9.3f V | %8.3f mA | %9.3f V",
                      200 + i, w, w,
                      w / 4000.0 * 10.0,
                      (w / 4000.0) * 16.0 + 4.0,
                      w / 4095.0 * 10.0);
        L.Emit(line);
    }
    link.Close();
    L.Emit("");
    L.Emit("# 判断方法：静态时 raw≈800 且不随工况变化 = 4 mA 断线/零点；");
    L.Emit("#           raw 随加热/加压变化才说明这一路真的接了传感器");
    L.Emit("# log saved: " + L.path);
    return 0;
}
// ---------------------------------------------------------------------------
// 7. Interlock digest: DM36 (limits) / DM38 (output read-back) bit by bit.
// ---------------------------------------------------------------------------
int ProbeInterlock(const std::string& cfgHint, int timeoutMs) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    ProbeLog L;
    L.Open("probe_interlock");
    omron::HostLinkConfig cfg = PlcHostCfg(root, timeoutMs);

    L.Emit("# interlock digest (DM36 limits / DM38 output readback, read only)");
    omron::HostLink link;
    std::string err;
    if (!link.Open(cfg, err)) { L.Emit("* OPEN FAILED: " + err); return 3; }

    omron::HostLinkResult r = link.FinsRead(36, 4);
    if (!r.ok) {
        L.Emit("* read DM36..DM39 failed: " + r.message);
        link.Close();
        return 4;
    }
    const std::vector<unsigned int> w = link.LastWords();
    link.Close();

    for (size_t k = 0; k < w.size(); ++k) {
        const unsigned dm = 36 + static_cast<unsigned>(k);
        const unsigned v = w[k] & 0xFFFFu;
        char head[160];
        std::snprintf(head, sizeof(head), "DM%-3u = %04X  %s", dm, v, DmWordHint(dm).c_str());
        L.Emit(head);
        for (int b = 15; b >= 0; --b) {
            char bit[64];
            std::snprintf(bit, sizeof(bit), "    .%02d %s", b, ((v >> b) & 1u) ? "ON " : "off");
            L.Emit(bit);
        }
    }
    L.Emit("");
    L.Emit("# 位序（哪一位是急停/门限位/油阀回读）仍需 CX-Programmer 的 IO 分配表确认");
    L.Emit("# log saved: " + L.path);
    return 0;
}
// ---- Modbus 模块 test main ----
int TestMainModbus(const ToolCtx& c) {
    const auto& args = c.args;
    const std::string& arg1 = c.arg1;
    const std::string& cfgPath = c.cfgPath;
    if (arg1 == "--modbus-probe") {
        return ProbeModbus(cfgPath);
    }
    if (arg1 == "--plc-scan") {
        std::string opt;
        unsigned from = 0, to = 2048;
        int timeout = 600;
        if (OptValue(args, "--from", opt)) from = static_cast<unsigned>(ParseIntOr(opt, 0));
        if (OptValue(args, "--to", opt)) to = static_cast<unsigned>(ParseIntOr(opt, 2048));
        if (OptValue(args, "--timeout", opt)) timeout = ParseIntOr(opt, 600);
        if (to > 4096) to = 4096;
        if (to <= from) to = from + 1;
        return ProbePlcScan(cfgPath, from, to, timeout);
    }
    if (arg1 == "--plc-io") {
        std::string opt;
        unsigned from = 0, to = 256;
        int timeout = 600;
        if (OptValue(args, "--from", opt)) from = static_cast<unsigned>(ParseIntOr(opt, 0));
        if (OptValue(args, "--to", opt)) to = static_cast<unsigned>(ParseIntOr(opt, 256));
        if (OptValue(args, "--timeout", opt)) timeout = ParseIntOr(opt, 600);
        if (to > 1024) to = 1024;
        if (to <= from) to = from + 1;
        return ProbePlcIo(cfgPath, from, to, timeout);
    }
    if (arg1 == "--plc-ai") {
        std::string opt;
        int timeout = 600;
        if (OptValue(args, "--timeout", opt)) timeout = ParseIntOr(opt, 600);
        return ProbePlcAi(cfgPath, timeout);
    }
    if (arg1 == "--interlock") {
        std::string opt;
        int timeout = 600;
        if (OptValue(args, "--timeout", opt)) timeout = ParseIntOr(opt, 600);
        return ProbeInterlock(cfgPath, timeout);
    }
    if (arg1 == "--watch") {
        std::string opt;
        int interval = 1000;
        int seconds = 0;
        if (OptValue(args, "--interval", opt)) interval = ParseIntOr(opt, 1000);
        if (OptValue(args, "--seconds", opt)) seconds = ParseIntOr(opt, 0);
        if (interval < 200) interval = 200;
        if (seconds < 0) seconds = 0;
        if (seconds > 3600) seconds = 3600;
        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        std::cout << "watch (read-only, Ctrl+C to stop): 1 line, refreshed in place\n";
        const int total = seconds > 0 ? (seconds * 1000) / interval : -1;
        for (int i = 0; total > 0 && i < total; ++i) {
            Sleep(static_cast<DWORD>(interval));
            char buf[8192] = {0};
            if (Core_GetSnapshot(buf, static_cast<int>(sizeof(buf))) != 0) continue;
            jsonx::Value snap;
            if (!jsonx::parse(buf, snap)) continue;
            // 快照 data 是数组（一次取走全部待取帧），诊断只关心最新那一帧。
            const jsonx::Value& data = snap.get("data");
            if (!data.isArray() || data.size() == 0) continue;
            const jsonx::Value& one = data.at(data.size() - 1);
            char line[512];
            std::snprintf(line, sizeof(line),
                          "t1=%8.2f t2=%7.2f p=%8.2f f=%9.2f plc=%s",
                          one.get("t1").asDouble(), one.get("t2").asDouble(),
                          one.get("pressure").asDouble(), one.get("flow").asDouble(),
                          one.get("plc_ok").asBool(true) ? "ok  " : "FAIL");
            std::printf("\r%s", line);
            std::fflush(stdout);
        }
        std::printf("\n");
        if (total < 0) {
            // unbounded until Ctrl+C, same as the plain headless mode
            g_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            SetConsoleCtrlHandler(ConsoleCtrlHandler, TRUE);
            for (;;) {
                if (WaitForSingleObject(g_stopEvent, static_cast<DWORD>(interval)) != WAIT_TIMEOUT) break;
                char buf[8192] = {0};
                if (Core_GetSnapshot(buf, static_cast<int>(sizeof(buf))) != 0) continue;
                jsonx::Value snap;
                if (!jsonx::parse(buf, snap)) continue;
                char line[512];
                std::snprintf(line, sizeof(line),
                              "t1=%8.2f t2=%7.2f p=%8.2f f=%9.2f plc=%s",
                              snap.get("t1").asDouble(), snap.get("t2").asDouble(),
                              snap.get("pressure").asDouble(), snap.get("flow").asDouble(),
                              snap.get("plc_ok").asBool(true) ? "ok  " : "FAIL");
                std::printf("\r%s", line);
                std::fflush(stdout);
            }
            std::printf("\n");
            CloseHandle(g_stopEvent);
        }
        CoreEngine::Instance().Stop();
        return 0;
    }
    if (arg1 == "--modbus-tcp-read") {
        std::string opt;
        int seconds = 0;
        int interval = 400;
        if (OptValue(args, "--seconds", opt)) seconds = ParseIntOr(opt, 0);
        if (OptValue(args, "--interval", opt)) interval = ParseIntOr(opt, 400);
        if (seconds <= 0) return ProbeModbus(cfgPath);   // single shot
        if (seconds > 600) seconds = 600;
        if (interval < 100) interval = 100;
        std::string err;
        if (!CoreEngine::Instance().Start(cfgPath, err)) {
            std::cerr << "core start failed: " << err << "\n";
            return 3;
        }
        const int ticks = (seconds * 1000) / interval;
        std::cout << "read-only poll: " << seconds << " s @ " << interval << " ms, "
                  << ticks << " ticks\n";
        for (int i = 0; i < ticks; ++i) {
            Sleep(static_cast<DWORD>(interval));
            char buf[8192] = {0};
            if (Core_GetSnapshot(buf, static_cast<int>(sizeof(buf))) != 0) continue;
            jsonx::Value snap;
            if (!jsonx::parse(buf, snap)) continue;
            // 快照 data 是数组（一次取走全部待取帧），诊断只关心最新那一帧。
            const jsonx::Value& data = snap.get("data");
            if (!data.isArray() || data.size() == 0) continue;
            const jsonx::Value& one = data.at(data.size() - 1);
            const jsonx::Value& mb = one.get("modbus");
            std::printf("t=%5.1fs mb_ok=%d pt1=%8.2f press=%7.2f flow=%8.2f\n",
                        (i + 1) * interval / 1000.0,
                        static_cast<int>(mb.get("ok").asBool(false)),
                        mb.get("values").get("pt1").asDouble(),
                        one.get("pressure").asDouble(),
                        one.get("flow").asDouble());
            std::fflush(stdout);
        }
        CoreEngine::Instance().Stop();
        return 0;
    }
    return kNotMine;
}

} // namespace afd
