// tools/tool_probe.cpp — 只读探针套件与确认状态（--probe / --probe-all / --probe-state）。
#include "tools/tools.h"

namespace afd {
int RunPlcHostlink(const std::string& cfg) { return ProbePlcDm(cfg, 0, 50, 600); }
int RunPlcScan(const std::string& cfg) { return ProbePlcScan(cfg, 0, 2048, 600); }
int RunPlcIo(const std::string& cfg) { return ProbePlcIo(cfg, 0, 256, 600); }
int RunPlcAi(const std::string& cfg) { return ProbePlcAi(cfg, 600); }
int RunTcp(const std::string& cfg) { return ProbeModbus(cfg); }
int RunRtuSweep(const std::string& cfg) { return ProbeRtuSweep(cfg, "", 1, 20, 150, false); }
int RunRtuSweepFast(const std::string& cfg) { return ProbeRtuSweep(cfg, "", 1, 20, 150, true); }
int RunAscii(const std::string& cfg) { return ProbeAdamAscii(cfg, "", 0, 1, 15, 250); }
int RunCsv(const std::string& cfg) { return ProbeCsvCheck(cfg); }
int RunInterlock(const std::string& cfg) { return ProbeInterlock(cfg, 600); }


const ProbeEntry kProbes[] = {
    {"plc_hostlink", "欧姆龙 HostLink 读 DM0 起 50 字", RunPlcHostlink, false},
    {"plc_dm_scan", "DM0~2047 全扫，只打印非零字", RunPlcScan, false},
    {"plc_io", "CIO 位区扫描（燃烧器干接点/限位/回读）", RunPlcIo, false},
    {"plc_ai", "内置模拟量输入 raw + 两套换算", RunPlcAi, false},
    // 网口那两台是同事自己加的硬件（他维护），跟本项目交付范围无关，本工程只保留
    // 既有曲线显示。所以这条探针保留、但不进批量巡检，避免每次巡检都去问别人的设备。
    {"modbus_tcp", "网口 Modbus 两台模块（192.168.1.11/.12，同事维护）", RunTcp, true},
    {"rtu_modbus", "485 总线 Modbus 全参数扫描", RunRtuSweepFast, false},
    {"rtu_ascii", "研华 ASCII 模块识别（$AAM / #AA）", RunAscii, false},
    {"csv_integrity", "CSV 表头/行号/时间戳自检", RunCsv, false},
    {"interlock", "DM36/DM38 联锁位摘要", RunInterlock, false},
};

const ProbeEntry* FindProbe(const std::string& key) {
    for (const auto& p : kProbes) if (key == p.key) return &p;
    return nullptr;
}

// Batch mode: run only the entries that are not yet confirmed. --force re-runs
// everything; individual entries remain runnable any time via --probe <key>.
int RunProbeAll(const std::string& cfgPath, bool force) {
    const auto st = LoadProbeState();
    int ran = 0, skipped = 0, ok = 0, bad = 0, manualSkip = 0;
    std::cout << "probe-all: " << (force ? "FORCE (全部重跑，仍跳过 manual 项)" : "只跑未确认项") << "\n";
    std::cout << "note: 本批量只发只读帧，任何写寄存器动作都不会在这里发生\n";
    for (const auto& p : kProbes) {
        if (p.manual) {
            std::cout << "[manual] " << p.key << "  手动项，批量不执行（单独跑：--probe " << p.key << "）\n";
            ++manualSkip;
            continue;
        }
        auto it = st.find(p.key);
        const bool confirmed = (it != st.end() && it->second.status == "confirmed");
        if (confirmed && !force) {
            std::cout << "[skip] " << p.key << "  已确认 " << it->second.when
                      << " - " << it->second.note << "\n";
            ++skipped;
            continue;
        }
        std::cout << "\n=== [" << p.key << "] " << p.title << " ===\n";
        const int rc = p.run(cfgPath);
        ++ran;
        if (rc == 0) { ++ok; SetProbeState(p.key, "confirmed", "rc=0"); }
        else { ++bad; SetProbeState(p.key, "failed", "rc=" + std::to_string(rc)); }
        std::cout << "--- " << p.key << " rc=" << rc << (rc == 0 ? " (命中)" : " (静默/失败)") << "\n";
    }
    std::cout << "\nprobe-all done: ran=" << ran << " ok=" << ok << " silent=" << bad
              << " skipped=" << skipped << " manual=" << manualSkip << "\n";
    std::cout << "state file: " << ProbeStatePath() << "\n";
    std::cout << "重跑已确认项：--probe-all --force   单项：--probe <key>\n";
    return 0;   // 静默也是一条有效结论，不当作命令失败
}
// ---- 探针套件 test main ----
int TestMainProbe(const ToolCtx& c) {
    const auto& args = c.args;
    const std::string& arg1 = c.arg1;
    const std::string& cfgPath = c.cfgPath;
    if (arg1 == "--probe-all") {
        return RunProbeAll(cfgPath, HasFlag(args, "--force"));
    }
    if (arg1 == "--probe-state") {
        return PrintProbeState();
    }
    if (arg1 == "--probe") {
        if (args.size() < 2) {
            std::cerr << "usage: --probe <key>   keys:\n";
            for (const auto& p : kProbes) std::cerr << "  " << p.key << "  " << p.title << "\n";
            return 2;
        }
        const ProbeEntry* p = FindProbe(args[1]);
        if (!p) { std::cerr << "unknown probe: " << args[1] << "\n"; return 2; }
        std::cout << "=== [" << p->key << "] " << p->title << " ===\n";
        const int rc = p->run(cfgPath);
        SetProbeState(p->key, rc == 0 ? "confirmed" : "failed", "rc=" + std::to_string(rc));
        std::cout << "--- rc=" << rc << (rc == 0 ? " (命中)" : " (静默/失败)") << "\n";
        return rc;
    }
    if (arg1 == "--probe-confirm" || arg1 == "--probe-unconfirm") {
        if (args.size() < 2) { std::cerr << "usage: " << arg1 << " <key>\n"; return 2; }
        SetProbeState(args[1], arg1 == "--probe-confirm" ? "confirmed" : "failed",
                      arg1 == "--probe-confirm" ? "manual" : "manual reset");
        std::cout << "state updated: " << args[1] << " -> "
                  << (arg1 == "--probe-confirm" ? "confirmed" : "failed") << "\n";
        return 0;
    }
    return kNotMine;
}

} // namespace afd