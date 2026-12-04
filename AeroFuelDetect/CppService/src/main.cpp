#include "core/core_api.h"
#include "core/core_engine.h"
#include "device/modbus_hub.h"
#include "platform/modbus_tcp.h"
#include "platform/serial_port.h"
#include "protocol/hostlink.h"
#include "protocol/modbus_rtu.h"
#include "report/report_csv.h"
#include "report/report_build.h"
#include "selftest.h"
#include "util/fileio.h"
#include "util/inifile.h"
#include "util/json_min.h"
#include "util/logger.h"

#include <windows.h>
#include <cctype>
#include <cstdio>
#include <ctime>
#include <filesystem>
#include <iostream>
#include <map>
#include <string>
#include <vector>

namespace {
HANDLE g_stopEvent = nullptr;
BOOL WINAPI ConsoleCtrlHandler(DWORD type) {
    if (type == CTRL_C_EVENT || type == CTRL_BREAK_EVENT || type == CTRL_CLOSE_EVENT) {
        if (g_stopEvent) SetEvent(g_stopEvent);
        return TRUE;
    }
    return FALSE;
}

std::string ExeDir() {
    wchar_t buf[MAX_PATH] = {0};
    GetModuleFileNameW(nullptr, buf, MAX_PATH);
    std::string path;
    const int n = WideCharToMultiByte(CP_UTF8, 0, buf, -1, nullptr, 0, nullptr, nullptr);
    path.resize(static_cast<size_t>(n > 0 ? n : 0));
    if (n > 0) WideCharToMultiByte(CP_UTF8, 0, buf, -1, &path[0], n, nullptr, nullptr);
    const size_t slash = path.find_last_of("\\/");
    return slash == std::string::npos ? std::string(".") : path.substr(0, slash);
}

std::string ReadAll(const std::string& path, bool& ok) {
    ok = false;
    FILE* fp = util::FopenUtf8(path, "rb");
    if (!fp) return std::string();
    std::string text;
    char buf[4096];
    size_t n = 0;
    while ((n = std::fread(buf, 1, sizeof(buf), fp)) > 0) text.append(buf, n);
    std::fclose(fp);
    ok = true;
    return text;
}

// Reads the configured Ethernet modules once and prints raw + engineering values.
// This is the on-site identification tool: the module returning ~2500 (25.00 degC)
// over 8 registers is the PT100 one, the module returning two live spans over 16
// registers is the analog one.
int ProbeModbus(const std::string& cfgHint) {
    const std::string cfgPath = cfgHint.empty() ? ExeDir() + "\\config\\service.json" : cfgHint;
    bool ok = false;
    const std::string text = ReadAll(cfgPath, ok);
    if (!ok) {
        std::cerr << "config not found: " << cfgPath << "\n";
        return 2;
    }
    jsonx::Value root;
    std::string perr;
    if (!jsonx::parse(text, root, &perr)) {
        std::cerr << "config JSON error: " << perr << "\n";
        return 2;
    }
    device::ModbusHub hub;
    std::string err;
    if (!hub.Init(root.get("modbus_tcp"), err)) {
        std::cerr << "modbus config: " << err << "\n";
        return 2;
    }
    std::cout << "config: " << cfgPath << "\n";
    for (const auto& d : hub.Devices()) {
        std::cout << mbnet::Client::PreviewFrame(d.cfg.unit, d.cfg.function,
                                                static_cast<unsigned int>(d.cfg.start),
                                                static_cast<unsigned int>(d.cfg.count))
                  << "  " << d.cfg.key << " " << d.cfg.ip << ":" << d.cfg.port << "\n";
    }
    hub.PollOnce();
    std::cout << hub.Json() << "\n";
    const bool any = hub.AnyOnline();
    std::cout << "# modules online: " << (any ? "yes" : "no (全部无应答)")
              << "  (mock=" << (hub.MockMode() ? "1" : "0") << ")\n";
    return any ? 0 : 4;
}

// ---------------------------------------------------------------------------
// On-site probes. Both are READ ONLY: they open a port, send read frames and
// print/log the raw answer. No register is ever written.
//
// Every line printed also goes to <exe dir>\logs\probe_*.log, so the file can be
// copied from the industrial PC and sent back for analysis. That log - not a
// screenshot - is what the next round of implementation is based on.
// ---------------------------------------------------------------------------

std::string TimeTag() {
    std::time_t t = std::time(nullptr);
    std::tm tmv{};
    localtime_s(&tmv, &t);
    char buf[32] = {0};
    std::strftime(buf, sizeof(buf), "%Y%m%d_%H%M%S", &tmv);
    return buf;
}

std::string LogStamp() {
    std::time_t t = std::time(nullptr);
    std::tm tmv{};
    localtime_s(&tmv, &t);
    char buf[32] = {0};
    std::strftime(buf, sizeof(buf), "[%H:%M:%S] ", &tmv);
    return buf;
}

bool OptValue(const std::vector<std::string>& args, const std::string& key, std::string& out) {
    for (size_t i = 0; i + 1 < args.size(); ++i) {
        if (args[i] == key) { out = args[i + 1]; return true; }
    }
    return false;
}

// "0100" / "0x0100" / "100" are all read as HEX; a trailing 'h' is accepted too.
unsigned ParseHexOrDec(const std::string& s, unsigned dflt) {
    std::string t = s;
    if (t.size() > 2 && (t[0] == '0') && (t[1] == 'x' || t[1] == 'X')) t = t.substr(2);
    if (!t.empty() && (t.back() == 'h' || t.back() == 'H')) t.pop_back();
    if (t.empty()) return dflt;
    for (char c : t) if (!std::isxdigit(static_cast<unsigned char>(c))) return dflt;
    return static_cast<unsigned>(std::stoul(t, nullptr, 16));
}

int ParseIntOr(const std::string& s, int dflt) {
    if (s.empty()) return dflt;
    for (char c : s) if (!std::isdigit(static_cast<unsigned char>(c))) return dflt;
    return static_cast<int>(std::stoi(s));
}

// Absolute DM index -> meaning. The frames carry HEX addresses, so "0100" is
// DM256, not D100: a hint table keyed on the relative offset inside the block
// mislabelled DM256 as "T1 thermocouple" on site. Everything here is the real
// decimal DM number.
std::string DmWordHint(unsigned dm) {
    if (dm <= 9) return "T" + std::to_string(dm + 1) + " (thermocouple, x0.1 C)";
    if (dm == 12) return "water-in temperature (x0.01 C)";
    if (dm == 14) return "water-out temperature (x0.01 C)";
    if (dm == 16) return "liquid temperature (x0.01 C)";
    if (dm == 31) return "stop test / return home (001F -> DM31)";
    if (dm == 36) return "limit bits (0024 -> DM36)";
    if (dm == 38) return "output readback (0026 -> DM38)";
    if (dm == 110) return "positioning block (006E -> DM110)";
    if (dm == 150) return "MODE_TEMP_CAL (0096 -> DM150)";
    if (dm == 151) return "MODE_HEAT_CAL (0097 -> DM151)";
    if (dm == 152) return "MODE_SAMPLE_TEST (0098 -> DM152)";
    if (dm == 153) return "legacy 0099 action (DM153)";
    return "unused by the old software";
}

void PlcSerialFromConfig(const jsonx::Value& plc, platform::SerialConfig& sc) {
    sc.port = plc.has("port") ? plc.get("port").asString() : std::string("COM2");
    sc.baud = static_cast<int>(plc.get("baud").asInt(38400));
    sc.dataBits = static_cast<int>(plc.get("data_bits").asInt(7));
    const std::string parity = plc.get("parity").asString("E");
    sc.parity = parity.empty() ? 'E' : static_cast<char>(std::toupper(static_cast<unsigned char>(parity[0])));
    sc.stopBits = static_cast<int>(plc.get("stop_bits").asInt(2));
    sc.readTimeoutMs = static_cast<int>(plc.get("timeout_ms").asInt(600));
    sc.writeTimeoutMs = 500;
}

int ProbePlcDm(const std::string& cfgHint, unsigned addr, unsigned count, int timeoutMs) {
    const std::string cfgPath = cfgHint.empty() ? ExeDir() + "\\config\\service.json" : cfgHint;
    bool ok = false;
    const std::string text = ReadAll(cfgPath, ok);
    if (!ok) {
        std::cerr << "config not found: " << cfgPath << "\n";
        return 2;
    }
    jsonx::Value root;
    std::string perr;
    if (!jsonx::parse(text, root, &perr)) {
        std::cerr << "config JSON error: " << perr << "\n";
        return 2;
    }

    util::EnsureDirUtf8(ExeDir() + "\\logs");
    const std::string logPath = ExeDir() + "\\logs\\probe_plc_" + TimeTag() + ".log";
    FILE* log = util::FopenUtf8(logPath, "wb");
    auto emit = [&](const std::string& line) {
        std::cout << line << "\n";
        if (log) std::fprintf(log, "%s%s\r\n", LogStamp().c_str(), line.c_str());
    };

    const jsonx::Value& plc = root.get("plc");
    omron::HostLinkConfig cfg;
    PlcSerialFromConfig(plc, cfg.serial);
    cfg.serial.readTimeoutMs = timeoutMs;
    cfg.unit = static_cast<int>(plc.get("unit").asInt(0));
    cfg.mode = omron::ProtoMode::FinsFa;
    const std::string enc = plc.get("address_encoding").asString("hex");
    cfg.encoding = (enc == "bcd") ? omron::AddrEncoding::Bcd : omron::AddrEncoding::Hex;
    cfg.responseTimeoutMs = timeoutMs;
    cfg.retries = 0;

    emit("# PLC DM read probe");
    emit("# config   : " + cfgPath);
    emit("# port     : " + platform::SerialPort::Describe(cfg.serial));
    emit("# frame    : " + omron::BuildFinsReadFrame(cfg.unit, addr, count) +
         omron::ComputeFcs(omron::BuildFinsReadFrame(cfg.unit, addr, count)) + "*\\r");
    emit("# request  : D" + omron::FormatAddress(addr, cfg.encoding) + " count=" +
         omron::FormatCount6(count));

    omron::HostLink link;
    std::string err;
    if (!link.Open(cfg, err)) {
        emit("* OPEN FAILED: " + err);
        emit("* check: COM2 exists, 38400-7E2, cable to the CP1H, old bench software closed");
        if (log) std::fclose(log);
        return 3;
    }
    omron::HostLinkResult r = link.FinsRead(addr, count);
    link.Close();

    emit("TX " + util::frameToText(r.tx));
    emit("RX " + util::frameToText(r.rx));
    emit("result   : ok=" + std::string(r.ok ? "1" : "0") +
         " timeout=" + std::string(r.timedOut ? "1" : "0") +
         " endcode=" + (r.endCode.empty() ? std::string("<none>") : r.endCode) +
         " rxLen=" + std::to_string(r.rx.size()));
    emit("message  : " + (r.message.empty() ? std::string("<none>") : r.message));
    if (!r.ok) {
        emit("* read failed; end code meaning: " +
             omron::EndCodeText(r.endCode.empty() ? std::string("----") : r.endCode));
        if (log) std::fclose(log);
        return 4;
    }

    emit("");
    emit("# HEX 地址口径：帧里写 0100 就是 DM256，不是 D100。DMdec 列才是真实十进制地址。");
    emit("idx  DMhex  DMdec  val_hex val_dec meaning");
    for (size_t i = 0; i < link.LastWords().size(); ++i) {
        const unsigned w = link.LastWords()[i];
        const unsigned dm = addr + static_cast<unsigned>(i);
        char hex[16] = {0};
        char dmHex[16] = {0};
        std::snprintf(hex, sizeof(hex), "%04X", w & 0xFFFFu);
        std::snprintf(dmHex, sizeof(dmHex), "D%04X", dm);
        char line[256] = {0};
        std::snprintf(line, sizeof(line), "%-4zu %-6s %-6u %-7s %-6u %s",
                      i, dmHex, dm, hex, w & 0xFFFFu, DmWordHint(dm).c_str());
        emit(line);
    }
    emit("");
    emit("# log saved: " + logPath);
    if (log) std::fclose(log);
    return 0;
}

struct RtuCandidate {
    unsigned addr;
    unsigned count;
    std::string why;
};

int ProbeRtu(const std::string& cfgHint, const std::string& portOv, int baudOv,
             int slaveFrom, int slaveTo, int timeoutMs) {
    const std::string cfgPath = cfgHint.empty() ? ExeDir() + "\\config\\service.json" : cfgHint;
    bool ok = false;
    const std::string text = ReadAll(cfgPath, ok);
    if (!ok) {
        std::cerr << "config not found: " << cfgPath << "\n";
        return 2;
    }
    jsonx::Value root;
    std::string perr;
    if (!jsonx::parse(text, root, &perr)) {
        std::cerr << "config JSON error: " << perr << "\n";
        return 2;
    }

    util::EnsureDirUtf8(ExeDir() + "\\logs");
    const std::string logPath = ExeDir() + "\\logs\\probe_rtu_" + TimeTag() + ".log";
    FILE* log = util::FopenUtf8(logPath, "wb");
    auto emit = [&](const std::string& line) {
        std::cout << line << "\n";
        if (log) std::fprintf(log, "%s%s\r\n", LogStamp().c_str(), line.c_str());
    };

    const jsonx::Value& analog = root.get("analog");
    platform::SerialConfig sc;
    sc.port = analog.has("port") ? analog.get("port").asString() : std::string("COM1");
    sc.baud = static_cast<int>(analog.get("baud").asInt(9600));
    sc.dataBits = static_cast<int>(analog.get("data_bits").asInt(8));
    const std::string parity = analog.get("parity").asString("N");
    sc.parity = parity.empty() ? 'N' : static_cast<char>(std::toupper(static_cast<unsigned char>(parity[0])));
    sc.stopBits = static_cast<int>(analog.get("stop_bits").asInt(1));
    sc.readTimeoutMs = timeoutMs;
    sc.writeTimeoutMs = 500;
    if (!portOv.empty()) sc.port = portOv;
    if (baudOv > 0) sc.baud = baudOv;

    // Candidates: the two frames the OLD software actually sent, plus the maps
    // written down in service.json, so one run covers every documented guess.
    std::vector<RtuCandidate> cands;
    cands.push_back({0x0000u, 2u, "old COM1 AForm4: 02 03 0000 0002"});
    cands.push_back({0x2000u, 9u, "old COM3 form2: 0x 03 2000 0009 (unit 1..8)"});
    cands.push_back({616u, 8u, "DTME08 PV1..PV8 at 0x0268"});
    cands.push_back({0u, 8u, "ADAM-4118 / ADAM-4117 AI at 40001..40008"});
    cands.push_back({0u, 1u, "single register probe"});
    for (size_t i = 0; i < analog.get("modules").size(); ++i) {
        const jsonx::Value& m = analog.get("modules").at(i);
        RtuCandidate c;
        c.addr = static_cast<unsigned>(m.get("start").asInt(0));
        c.count = static_cast<unsigned>(m.get("count").asInt(8));
        c.why = "service.json module " + m.get("name").asString("?");
        cands.push_back(c);
    }

    emit("# Modbus RTU read probe (read only, fc03/fc04 only)");
    emit("# config   : " + cfgPath);
    emit("# port     : " + platform::SerialPort::Describe(sc));
    emit("# slaves   : " + std::to_string(slaveFrom) + ".." + std::to_string(slaveTo));
    emit("# note     : fc03 = holding registers, fc04 = input registers; ADAM-4117/4118 reject 04");

    modbus::RtuMaster master;
    modbus::RtuConfig rc;
    rc.serial = sc;
    rc.responseTimeoutMs = timeoutMs;
    std::string err;
    if (!master.Open(rc, err)) {
        emit("* OPEN FAILED: " + err);
        emit("* check: port not held by the old software / another tool, cabling, converter power");
        if (log) std::fclose(log);
        return 3;
    }

    int answered = 0;
    for (int slave = slaveFrom; slave <= slaveTo; ++slave) {
        for (int fc : {3, 4}) {
            for (const auto& c : cands) {
                modbus::RtuResult r = (fc == 4) ? master.ReadInput(slave, c.addr, c.count)
                                                : master.ReadHolding(slave, c.addr, c.count);
                if (r.message == "no response (timeout)") continue;   // keep the log short
                ++answered;
                char head[256] = {0};
                std::snprintf(head, sizeof(head), "slave=%02d fc=%02d addr=0x%04X count=%u : %s",
                              slave, fc, c.addr, c.count, r.message.c_str());
                emit(std::string(head) + "   (" + c.why + ")");
                emit("   TX " + util::frameToText(r.tx));
                if (!r.rx.empty()) emit("   RX " + util::frameToText(r.rx));
                if (r.ok) {
                    std::string words;
                    for (size_t i = 0; i < master.LastWords().size(); ++i) {
                        char w[16] = {0};
                        std::snprintf(w, sizeof(w), " %04X=%u", master.LastWords()[i] & 0xFFFFu,
                                      master.LastWords()[i] & 0xFFFFu);
                        words += w;
                    }
                    emit("   WORDS" + std::string(words.empty() ? " <none>" : words));
                }
            }
        }
    }
    master.Close();
    emit("");
    emit(std::string("# slaves answering anything: ") + std::to_string(answered) + " attempt(s)");
    emit("# an all-silent log means: wrong port, wrong baud/parity, no converter power, or");
    emit("# the unit really speaks a private protocol (FIDAMAT 6 / native U23 / O61 = ELAN/CSM).");
    emit("# log saved: " + logPath);
    if (log) std::fclose(log);
    return 0;
}

bool HasFlag(const std::vector<std::string>& args, const std::string& key) {
    for (const auto& a : args) if (a == key) return true;
    return false;
}

// Every ON/mode command must name the command that undoes it, so the operator can
// stop the bench with one more single-shot command instead of hunting for the exit.
std::string PairedStopAct(const std::string& act) {
    const std::string onSuffix = "_ON";
    if (act.size() > onSuffix.size() &&
        act.compare(act.size() - onSuffix.size(), onSuffix.size(), onSuffix) == 0) {
        return act.substr(0, act.size() - onSuffix.size()) + "_OFF";
    }
    if (act == "STOP_TEST") return act;                      // already the stop
    if (act == "OUT1_OFF" || act == "OUT2_OFF" || act == "OUT3_OFF" || act == "BURNER_OFF")
        return act;                                          // already off
    return "STOP_TEST";                                      // any mode/start -> stop test
}

// One Host Link write frame, then exit. No polling, no retry loop: a register write
// is a single deliberate shot, and the operator re-runs it if it failed.
int PlcWriteOnce(const std::string& cfgHint, unsigned addr, unsigned value, int timeoutMs) {
    const std::string cfgPath = cfgHint.empty() ? ExeDir() + "\\config\\service.json" : cfgHint;
    bool ok = false;
    const std::string text = ReadAll(cfgPath, ok);
    if (!ok) {
        std::cerr << "config not found: " << cfgPath << "\n";
        return 2;
    }
    jsonx::Value root;
    std::string perr;
    if (!jsonx::parse(text, root, &perr)) {
        std::cerr << "config JSON error: " << perr << "\n";
        return 2;
    }
    const jsonx::Value& plc = root.get("plc");
    omron::HostLinkConfig cfg;
    PlcSerialFromConfig(plc, cfg.serial);
    cfg.serial.readTimeoutMs = timeoutMs;
    cfg.unit = static_cast<int>(plc.get("unit").asInt(0));
    cfg.mode = omron::ProtoMode::FinsFa;
    const std::string enc = plc.get("address_encoding").asString("hex");
    cfg.encoding = (enc == "bcd") ? omron::AddrEncoding::Bcd : omron::AddrEncoding::Hex;
    cfg.responseTimeoutMs = timeoutMs;
    cfg.retries = 0;

    util::EnsureDirUtf8(ExeDir() + "\\logs");
    const std::string logPath = ExeDir() + "\\logs\\probe_write_" + TimeTag() + ".log";
    FILE* log = util::FopenUtf8(logPath, "wb");
    auto emit = [&](const std::string& line) {
        std::cout << line << "\n";
        if (log) std::fprintf(log, "%s%s\r\n", LogStamp().c_str(), line.c_str());
    };

    emit("# single write, one frame only");
    emit("# config : " + cfgPath);
    emit("# port   : " + platform::SerialPort::Describe(cfg.serial));
    emit("# target : " + std::string("D") + omron::FormatAddress(addr, cfg.encoding) +
         " (DM" + std::to_string(addr) + ") <- " + std::to_string(value));
    emit("# hint   : " + DmWordHint(addr));

    omron::HostLink link;
    std::string err;
    if (!link.Open(cfg, err)) {
        emit("* OPEN FAILED: " + err);
        if (log) std::fclose(log);
        return 3;
    }
    omron::HostLinkResult r = link.FinsWrite(addr, {value});
    link.Close();
    emit("TX " + util::frameToText(r.tx));
    emit("RX " + util::frameToText(r.rx));
    emit("result : ok=" + std::string(r.ok ? "1" : "0") +
         " endcode=" + (r.endCode.empty() ? std::string("<none>") : r.endCode) +
         " " + r.message);
    emit("# log saved: " + logPath);
    if (log) std::fclose(log);
    return r.ok ? 0 : 4;
}

// What the operators always have to ask on the phone: which paths is this exe
// actually using, what is configured, and how big have the logs/CSVs grown.
int RunDiag(const std::string& cfgHint) {
    const std::string cfgPath = cfgHint.empty() ? ExeDir() + "\\config\\service.json" : cfgHint;
    bool ok = false;
    const std::string text = ReadAll(cfgPath, ok);
    if (!ok) {
        std::cout << "config not found: " << cfgPath << "\n";
        return 2;
    }
    jsonx::Value root;
    std::string perr;
    if (!jsonx::parse(text, root, &perr)) {
        std::cout << "config JSON error: " << perr << "\n";
        return 2;
    }
    std::cout << "exe dir    : " << ExeDir() << "\n";
    std::cout << "config     : " << cfgPath << "\n";
    std::cout << "log dir    : " << root.get("log_dir").asString("logs")
              << "  (log.max_mb=" << root.get("log").get("max_mb").asDouble(20.0)
              << ", 旧日志不自动删除)\n";
    std::cout << "data dir   : " << root.get("data_dir").asString("data")
              << "  (csv.max_mb=" << root.get("csv").get("max_mb").asDouble(50.0)
              << ", 旧 CSV 不自动删除)\n";
    std::cout << "trace_frames: " << (root.get("trace_frames").asBool(false) ? "on (verbose)" : "off") << "\n";
    std::cout << "alarm      : " << (root.get("alarm").get("enabled").asBool(true) ? "on" : "off")
              << " skip_uncalibrated=" << (root.get("alarm").get("skip_uncalibrated").asBool(true) ? "1" : "0")
              << "\n";
    const jsonx::Value& plc = root.get("plc");
    std::cout << "plc        : " << plc.get("port").asString("COM2") << " "
              << plc.get("baud").asInt(38400) << "-" << plc.get("data_bits").asInt(7)
              << plc.get("parity").asString("E") << plc.get("stop_bits").asInt(2)
              << " unit=" << plc.get("unit").asInt(0)
              << " enc=" << plc.get("address_encoding").asString("hex") << "\n";
    const jsonx::Value& mb = root.get("modbus_tcp");
    std::cout << "modbus_tcp : " << (mb.get("enabled").asBool(false) ? "on" : "off")
              << " mock=" << (mb.get("mock").asBool(false) ? "1" : "0")
              << " t1_from_pt100=" << (mb.get("t1_from_pt100").asBool(false) ? "1" : "0") << "\n";
    for (size_t i = 0; i < mb.get("devices").size(); ++i) {
        const jsonx::Value& d = mb.get("devices").at(i);
        std::cout << "  - " << d.get("key").asString("?") << " " << d.get("ip").asString("")
                  << ":" << d.get("port").asInt(502) << " fc" << d.get("function").asInt(4)
                  << " start=" << d.get("start").asInt(0) << " count=" << d.get("count").asInt(0) << "\n";
    }
    std::cout << "com ports  : " << platform::EnumeratePorts() << "\n";

    const std::string ini = ExeDir() + "\\config\\IniSetting.ini";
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
// ===========================================================================
// Probe suite (2026-12-01). Everything here is READ ONLY. 设备写指令不在这一套里，
// 只能人工用 --io-on / --io-off / --act 一条一条敲。
//
// Why the suite exists: on site we could only prove the Host Link leg. The
// remaining legs (ADAM ASCII / Modbus RTU slaves / CIO inputs / built-in AI)
// stayed unproven because each needs a different entry point and a different
// guess at serial parameters. Each probe therefore:
//   * writes its own logs\probe_*.log (the file, not a screenshot, comes back),
//   * returns 0 when it found something and 4 when the bus stayed silent,
//   * records that verdict in logs\probe_state.txt, so --probe-all can skip
//     entries the site has already confirmed and only re-run the open ones.
// ===========================================================================

struct ProbeLog {
    FILE* fp = nullptr;
    std::string path;
    void Open(const std::string& name) {
        util::EnsureDirUtf8(ExeDir() + "\\logs");
        path = ExeDir() + "\\logs\\" + name + "_" + TimeTag() + ".log";
        fp = util::FopenUtf8(path, "wb");
    }
    void Emit(const std::string& line) const {
        std::cout << line << "\n";
        if (fp) std::fprintf(fp, "%s%s\r\n", LogStamp().c_str(), line.c_str());
    }
    ~ProbeLog() { if (fp) std::fclose(fp); }
};

// CR/LF and non printable bytes turned into readable text, so one log line stays
// one line even when a device answers with control characters.
std::string SafeText(const std::string& s) {
    std::string out;
    for (char c : s) {
        const unsigned char u = static_cast<unsigned char>(c);
        if (c == '\r') out += "\\r";
        else if (c == '\n') out += "\\n";
        else if (u < 0x20 || u > 0x7E) { char b[8]; std::snprintf(b, sizeof(b), "[%02X]", u); out += b; }
        else out += c;
    }
    return out;
}

bool LoadConfigRoot(const std::string& cfgHint, jsonx::Value& root, std::string& cfgPath) {
    cfgPath = cfgHint.empty() ? ExeDir() + "\\config\\service.json" : cfgHint;
    bool ok = false;
    const std::string text = ReadAll(cfgPath, ok);
    if (!ok) { std::cerr << "config not found: " << cfgPath << "\n"; return false; }
    std::string perr;
    if (!jsonx::parse(text, root, &perr)) { std::cerr << "config JSON error: " << perr << "\n"; return false; }
    return true;
}

omron::HostLinkConfig PlcHostCfg(const jsonx::Value& root, int timeoutMs) {
    omron::HostLinkConfig cfg;
    PlcSerialFromConfig(root.get("plc"), cfg.serial);
    cfg.serial.readTimeoutMs = timeoutMs;
    cfg.unit = static_cast<int>(root.get("plc").get("unit").asInt(0));
    cfg.mode = omron::ProtoMode::FinsFa;
    const std::string enc = root.get("plc").get("address_encoding").asString("hex");
    cfg.encoding = (enc == "bcd") ? omron::AddrEncoding::Bcd : omron::AddrEncoding::Hex;
    cfg.responseTimeoutMs = timeoutMs;
    cfg.retries = 0;
    return cfg;
}

// Absolute path for a config directory that may be relative to the exe.
std::string ResolveDir(const jsonx::Value& root, const char* key, const char* dflt) {
    std::string d = root.get(key).asString(dflt);
    if (d.empty()) d = dflt;
    if (d.size() > 1 && d[1] == ':') return d;            // already absolute
    if (!d.empty() && (d[0] == '\\' || d[0] == '/')) return d;
    return ExeDir() + "\\" + d;
}

// ---------------------------------------------------------------------------
// 1. Advantech ASCII probe. ADAM-4117/4118 ship in ASCII mode: "$AAM\r" returns
//    the module name, "#AA\r" returns the channel values. A Modbus 03 frame gets
//    silence from such a module - which is exactly why the earlier RTU sweep
//    proved nothing.
// ---------------------------------------------------------------------------
int ProbeAdamAscii(const std::string& cfgHint, const std::string& portOv, int baudOv,
                   int from, int to, int timeoutMs) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    ProbeLog L;
    L.Open("probe_ascii");

    const jsonx::Value& analog = root.get("analog");
    platform::SerialConfig sc;
    sc.port = analog.has("port") ? analog.get("port").asString("COM1") : std::string("COM1");
    sc.baud = static_cast<int>(analog.get("baud").asInt(9600));
    sc.dataBits = static_cast<int>(analog.get("data_bits").asInt(8));
    const std::string parity = analog.get("parity").asString("N");
    sc.parity = parity.empty() ? 'N' : static_cast<char>(std::toupper(static_cast<unsigned char>(parity[0])));
    sc.stopBits = static_cast<int>(analog.get("stop_bits").asInt(1));
    sc.readTimeoutMs = timeoutMs;
    sc.writeTimeoutMs = 500;
    if (!portOv.empty()) sc.port = portOv;
    if (baudOv > 0) sc.baud = baudOv;

    L.Emit("# Advantech ASCII probe (read only: $AAM = module name, #AA = channel values)");
    L.Emit("# config : " + cfgPath);
    L.Emit("# port   : " + platform::SerialPort::Describe(sc));
    L.Emit("# slaves : " + std::to_string(from) + ".." + std::to_string(to));
    L.Emit("# note   : ADAM-4117/4118 出厂默认 ASCII，先看这里有没有名字回来");

    platform::SerialPort sp;
    std::string err;
    if (!sp.Open(sc, err)) {
        L.Emit("* OPEN FAILED: " + err);
        L.Emit("* 端口被旧程序/别的工具占用，或转换器没上电");
        return 3;
    }

    int hits = 0;
    for (int a = from; a <= to; ++a) {
        char cmd[24];
        std::snprintf(cmd, sizeof(cmd), "$%02dM\r", a);
        sp.FlushInput();
        if (!sp.Write(cmd, err)) { L.Emit("* write failed: " + err); break; }
        std::string rx;
        if (!sp.ReadIdle(rx, 60, timeoutMs, err) || rx.empty()) continue;

        ++hits;
        L.Emit("addr " + std::to_string(a) + "  name     <- " + SafeText(rx));

        char cmd2[16];
        std::snprintf(cmd2, sizeof(cmd2), "#%02d\r", a);
        sp.FlushInput();
        if (sp.Write(cmd2, err)) {
            std::string rx2;
            if (sp.ReadIdle(rx2, 60, timeoutMs, err) && !rx2.empty())
                L.Emit("            channels <- " + SafeText(rx2));
        }
        char cmd3[16];
        std::snprintf(cmd3, sizeof(cmd3), "$%02d2\r", a);
        sp.FlushInput();
        if (sp.Write(cmd3, err)) {
            std::string rx3;
            if (sp.ReadIdle(rx3, 60, timeoutMs, err) && !rx3.empty())
                L.Emit("            config   <- " + SafeText(rx3));
        }
    }
    sp.Close();

    L.Emit("");
    L.Emit("# modules answering ASCII: " + std::to_string(hits));
    if (hits == 0) {
        L.Emit("# 全静默：可能 ①模块已在 Utility 里切成 Modbus（那就用 --rtu-scan）");
        L.Emit("#            ②波特率/校验不对（试 --baud 9600 / 19200 / 38400）");
        L.Emit("#            ③这口没有接 485 转换器");
    }
    L.Emit("# log saved: " + L.path);
    return hits > 0 ? 0 : 4;
}

// ---------------------------------------------------------------------------
// 2. Modbus RTU full sweep: baud x parity x slave, fc03 count=1. Any answer that
//    is not a timeout counts as "a slave is there" (exception replies included).
// ---------------------------------------------------------------------------
int ProbeRtuSweep(const std::string& cfgHint, const std::string& portOv, int from, int to,
                  int timeoutMs, bool fastOnly) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    ProbeLog L;
    L.Open("probe_rtuscan");

    const jsonx::Value& analog = root.get("analog");
    platform::SerialConfig base;
    base.port = analog.has("port") ? analog.get("port").asString("COM1") : std::string("COM1");
    base.dataBits = 8;
    base.stopBits = 1;
    base.readTimeoutMs = timeoutMs;
    base.writeTimeoutMs = 500;
    if (!portOv.empty()) base.port = portOv;

    std::vector<int> bauds = fastOnly ? std::vector<int>{9600, 19200}
                                      : std::vector<int>{9600, 19200, 38400, 115200};
    std::vector<char> pars = fastOnly ? std::vector<char>{'N'} : std::vector<char>{'N', 'E'};

    L.Emit("# Modbus RTU sweep (read only, fc03 addr=0 count=1)");
    L.Emit("# base   : " + platform::SerialPort::Describe(base));
    L.Emit("# slaves : " + std::to_string(from) + ".." + std::to_string(to) +
           (fastOnly ? " (fast: 9600/19200 8N1 only)" : " (full: 9600..115200 x N/E)"));
    L.Emit("# note   : 有回帧就说明这个口上有从站，exception 也算");

    int hits = 0;
    for (int baud : bauds) {
        for (char par : pars) {
            platform::SerialConfig sc = base;
            sc.baud = baud;
            sc.parity = par;
            modbus::RtuConfig rc;
            rc.serial = sc;
            rc.responseTimeoutMs = timeoutMs;

            modbus::RtuMaster master;
            std::string err;
            if (!master.Open(rc, err)) {
                L.Emit("* open " + platform::SerialPort::Describe(sc) + " failed: " + err);
                continue;
            }
            for (int s = from; s <= to; ++s) {
                modbus::RtuResult r = master.ReadHolding(s, 0, 1);
                if (r.message.find("timeout") != std::string::npos) continue;
                ++hits;
                char head[256];
                std::snprintf(head, sizeof(head), "HIT %d,%d%c%d slave=%02d : %s",
                              baud, 8, par, 1, s, r.message.c_str());
                L.Emit(head);
                L.Emit("   TX " + util::frameToText(r.tx));
                if (!r.rx.empty()) L.Emit("   RX " + util::frameToText(r.rx));
                // A live slave usually answers the 8-channel map as well.
                modbus::RtuResult r8 = master.ReadHolding(s, 0, 8);
                if (r8.ok) {
                    std::string words;
                    for (size_t i = 0; i < master.LastWords().size(); ++i) {
                        char w[24];
                        std::snprintf(w, sizeof(w), " [%zu]%04X=%u", i,
                                      master.LastWords()[i] & 0xFFFFu, master.LastWords()[i] & 0xFFFFu);
                        words += w;
                    }
                    L.Emit("   8ch " + words);
                }
            }
            master.Close();
        }
    }
    L.Emit("");
    L.Emit("# slaves answering: " + std::to_string(hits));
    if (hits == 0) L.Emit("# 全静默：改用 --adam-ascii 再试一遍（模块可能还是 ASCII 模式）");
    L.Emit("# log saved: " + L.path);
    return hits > 0 ? 0 : 4;
}

// ---------------------------------------------------------------------------
// 2b. Raw frame replay (--replay). Puts EXACTLY the byte string on the wire that
//     the old program put there (a hand-computed CRC goes out unchanged, the
//     frame is never regenerated by a master class), so the questions the other
//     probes cannot ask become one command:
//        * "the form2 0x2000 group, but on COM1"
//        * "the AForm4 0x0000 frame, but on COM3"
//        * "the two non-standard form2 frames (fc 0x30 / 0x80 Developer)"
//        * "the new Host Link poll frames against the PLC"
//        * "the five RS485 module frames, one by one"
//     READ ONLY: no write frame exists in this probe. Writes stay on
//     --io-on / --io-off / --act, one frame per command, typed by a human.
// ---------------------------------------------------------------------------
struct ReplayFrame {
    std::string bytes;
    std::string why;
    int kind = 0;   // 0 Modbus RTU, 1 Host Link FINS, 2 ASCII line, 9 raw/any
    int unit = 0;   // expected slave, only for kind 0
};

std::string BytesFromHex(const std::string& text) {
    std::string out;
    int hi = -1;
    for (char c : text) {
        if (c == ' ' || c == '\t' || c == ',' || c == '-' || c == '_') continue;
        int v = -1;
        if (c >= '0' && c <= '9') v = c - '0';
        else if (c >= 'a' && c <= 'f') v = c - 'a' + 10;
        else if (c >= 'A' && c <= 'F') v = c - 'A' + 10;
        else continue;
        if (hi < 0) hi = v;
        else { out.push_back(static_cast<char>((hi << 4) | v)); hi = -1; }
    }
    return out;
}

ReplayFrame MakeRtuFrame(int unit, int fc, unsigned addr, unsigned count, const std::string& why) {
    std::string f;
    f.push_back(static_cast<char>(unit & 0xFF));
    f.push_back(static_cast<char>(fc & 0xFF));
    f.push_back(static_cast<char>((addr >> 8) & 0xFF));
    f.push_back(static_cast<char>(addr & 0xFF));
    f.push_back(static_cast<char>((count >> 8) & 0xFF));
    f.push_back(static_cast<char>(count & 0xFF));
    const unsigned crc = modbus::Crc16(f);
    f.push_back(static_cast<char>(crc & 0xFF));          // low byte first
    f.push_back(static_cast<char>((crc >> 8) & 0xFF));
    ReplayFrame r;
    r.bytes = f;
    r.why = why;
    r.kind = 0;
    r.unit = unit;
    return r;
}

bool BuildReplaySet(const std::string& name, std::vector<ReplayFrame>& out, std::string& err) {
    const std::string n = name.empty() ? std::string("legacy") : name;
    auto addFrame = [&](const std::string& b, const std::string& why, int kind, int unit) {
        ReplayFrame r;
        r.bytes = b;
        r.why = why;
        r.kind = kind;
        r.unit = unit;
        out.push_back(r);
    };

    if (n == "com1" || n == "legacy" || n == "all") {
        out.push_back(MakeRtuFrame(2, 3, 0x0000u, 2u,
                                   "old AForm4 COM1: 02 03 0000 0002 (the only frame COM1 sent)"));
    }
    if (n == "form2" || n == "legacy" || n == "all") {
        for (int u = 1; u <= 8; ++u) {
            out.push_back(MakeRtuFrame(u, 3, 0x2000u, 9u,
                                       "old form2 COM3 unit " + std::to_string(u) +
                                       ": 0" + std::to_string(u) + " 03 2000 0009"));
        }
    }
    if (n == "form2x" || n == "legacy" || n == "all") {
        addFrame(BytesFromHex("06 30 10 00 01 63 05"),
                 "old form2 j3k: fc 0x30, non-standard (form2.cs:1102)", 9, 0);
        addFrame(BytesFromHex("80 72 65 70 6F 6C 65 76 65 44 01"),
                 "old form2 j1k: 0x80 + 'Developer' reversed + 1 param byte"
                 " (form2.cs:1135, param byte 0x01 is a placeholder)", 9, 0);
    }
    if (n == "hostlink" || n == "all") {
        addFrame(omron::BuildFinsReadFrame(0, 0x0000u, 50u),
                 "new plc poll: DM0000..DM0049, 50 words", 1, 0);
        addFrame(omron::BuildFinsReadFrame(0, 0x0024u, 1u),
                 "new plc: DM0024 limit bits", 1, 0);
        addFrame(omron::BuildFinsReadFrame(0, 0x0026u, 1u),
                 "new plc: DM0026 output states", 1, 0);
        addFrame(omron::BuildFinsReadFrameArea(0, omron::kAreaCio, 0x0000u, 16u),
                 "new plc: CIO B0 0000, 16 words (built-in analog inputs)", 1, 0);
    }
    if (n == "analog" || n == "all") {
        out.push_back(MakeRtuFrame(1, 3, 616u, 8u, "DTME08 PV1..PV8 @0x0268, x10"));
        out.push_back(MakeRtuFrame(2, 3, 0u, 8u, "TC4118 AI 40001..40008 (16 bit AD)"));
        out.push_back(MakeRtuFrame(3, 3, 0u, 8u, "AI4117 AI 40001..40008 (16 bit AD)"));
        out.push_back(MakeRtuFrame(4, 3, 0u, 2u, "U23 float32, 2 registers"));
        out.push_back(MakeRtuFrame(5, 3, 0u, 2u, "O61 float32, 2 registers"));
    }
    if (n == "adam" || n == "all") {
        for (int a = 1; a <= 5; ++a) {
            char cmd[24];
            std::snprintf(cmd, sizeof(cmd), "$%02dM\r", a);
            addFrame(cmd, "Advantech ASCII module name ($AAM), module " + std::to_string(a), 2, a);
            std::snprintf(cmd, sizeof(cmd), "#%02d\r", a);
            addFrame(cmd, "Advantech ASCII channel values (#AA), module " + std::to_string(a), 2, a);
        }
    }
    if (n != "com1" && n != "form2" && n != "form2x" && n != "legacy" && n != "all" &&
        n != "hostlink" && n != "analog" && n != "adam") {
        err = "unknown set '" + n + "'   sets: com1 form2 form2x legacy hostlink analog adam all";
        return false;
    }
    return true;
}

struct ReplayOpts {
    std::string set = "legacy";
    std::string port;          // empty = the port in service.json
    std::string base = "analog";  // "analog" (9600-8N1) or "plc" (38400-7E2)
    int baud = 0;
    int dataBits = 0;
    int stopBits = 0;
    char parity = 0;           // 0 = keep the config value
    int timeoutMs = 500;
    int gapMs = 30;
    std::string extraHex;
};

int ProbeReplay(const std::string& cfgHint, const ReplayOpts& o) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    std::vector<ReplayFrame> frames;
    std::string ferr;
    if (!BuildReplaySet(o.set, frames, ferr)) { std::cerr << ferr << "\n"; return 2; }
    if (!o.extraHex.empty()) {
        ReplayFrame r;
        r.bytes = BytesFromHex(o.extraHex);
        if (r.bytes.empty()) { std::cerr << "--hex parse failed\n"; return 2; }
        r.why = "user --hex";
        r.kind = 9;
        frames.push_back(r);
    }
    if (frames.empty()) { std::cerr << "no frame to send\n"; return 2; }

    ProbeLog L;
    L.Open("probe_replay_" + (o.set.empty() ? std::string("hex") : o.set));

    const jsonx::Value& base = (o.base == "plc") ? root.get("plc") : root.get("analog");
    platform::SerialConfig sc;
    sc.port = base.has("port") ? base.get("port").asString("COM1") : std::string("COM1");
    sc.baud = static_cast<int>(base.get("baud").asInt(9600));
    sc.dataBits = static_cast<int>(base.get("data_bits").asInt(8));
    {
        const std::string par = base.get("parity").asString("N");
        sc.parity = par.empty() ? 'N'
                                : static_cast<char>(std::toupper(static_cast<unsigned char>(par[0])));
    }
    sc.stopBits = static_cast<int>(base.get("stop_bits").asInt(1));
    sc.readTimeoutMs = o.timeoutMs;
    sc.writeTimeoutMs = 500;
    if (!o.port.empty()) sc.port = o.port;
    if (o.baud > 0) sc.baud = o.baud;
    if (o.dataBits > 0) sc.dataBits = o.dataBits;
    if (o.stopBits > 0) sc.stopBits = o.stopBits;
    if (o.parity != 0) sc.parity = o.parity;

    L.Emit("# raw frame replay (READ ONLY, this probe holds no write frame)");
    L.Emit("# config : " + cfgPath);
    L.Emit("# port   : " + platform::SerialPort::Describe(sc));
    L.Emit("# set    : " + o.set + "   frames=" + std::to_string(frames.size()) +
           "   gap=" + std::to_string(o.gapMs) + " ms");
    L.Emit("# note   : 字节原样发出，CRC 不重算；每帧判 HIT / EXCEPTION / JUNK / TIMEOUT");

    platform::SerialPort sp;
    std::string err;
    if (!sp.Open(sc, err)) {
        L.Emit("* OPEN FAILED: " + err);
        L.Emit("* 端口被旧程序或串口助手占用，或本机没有这个口号");
        return 3;
    }

    auto verdict = [&](const ReplayFrame& f, const std::string& rx) -> std::string {
        if (rx.empty()) return "TIMEOUT";
        if (f.kind == 1) {
            std::vector<unsigned int> words;
            std::string ec, msg;
            if (omron::ParseFinsResponse(rx, words, ec, msg)) {
                return "HIT hostlink end=" + (ec.empty() ? std::string("????") : ec) +
                       " words=" + std::to_string(words.size());
            }
            return "JUNK hostlink " + SafeText(rx.substr(0, 24));
        }
        if (f.kind == 2) return "HIT ascii " + SafeText(rx);
        if (f.kind == 9) return "HIT raw " + SafeText(rx);
        const int unit = static_cast<int>(static_cast<unsigned char>(rx[0]));
        if (rx.size() >= 2 && (static_cast<unsigned char>(rx[1]) & 0x80)) {
            const int code = rx.size() >= 3 ? static_cast<int>(static_cast<unsigned char>(rx[2])) : 0;
            return "EXCEPTION unit=" + std::to_string(unit) + " code=" + std::to_string(code);
        }
        if (rx.size() >= 4) {
            const std::string body = rx.substr(0, rx.size() - 2);
            const unsigned crc = modbus::Crc16(body);
            const unsigned got = static_cast<unsigned>(static_cast<unsigned char>(rx[rx.size() - 2])) |
                                 (static_cast<unsigned>(static_cast<unsigned char>(rx[rx.size() - 1])) << 8);
            if (crc == got) {
                return unit == f.unit ? "HIT crc ok" : "HIT crc ok, unit=" + std::to_string(unit);
            }
        }
        return "JUNK " + SafeText(rx.substr(0, 24));
    };

    int hits = 0, exceptions = 0, silent = 0, junk = 0;
    for (size_t i = 0; i < frames.size(); ++i) {
        const ReplayFrame& f = frames[i];
        char idx[40];
        std::snprintf(idx, sizeof(idx), "[%02zu/%02zu] ", i + 1, frames.size());
        sp.FlushInput();
        if (!sp.Write(f.bytes, err)) {
            L.Emit(std::string(idx) + "* write failed: " + err);
            break;
        }
        std::string rx;
        const ULONGLONG t0 = GetTickCount64();
        sp.ReadIdle(rx, 60, o.timeoutMs, err);
        const ULONGLONG dt = GetTickCount64() - t0;
        L.Emit(std::string(idx) + f.why);
        L.Emit("   TX " + util::frameToText(f.bytes));
        if (rx.empty()) {
            L.Emit("   RX -   (" + std::to_string(dt) + " ms)");
            L.Emit("   -> TIMEOUT");
            ++silent;
        } else {
            L.Emit("   RX " + util::frameToText(rx) + "  (" + std::to_string(dt) + " ms)");
            const std::string v = verdict(f, rx);
            L.Emit("   -> " + v);
            if (v.rfind("HIT", 0) == 0) ++hits;
            else if (v.rfind("EXCEPTION", 0) == 0) { ++hits; ++exceptions; }
            else ++junk;
        }
        if (o.gapMs > 0 && i + 1 < frames.size()) Sleep(static_cast<DWORD>(o.gapMs));
    }
    sp.Close();

    L.Emit("");
    L.Emit("# hit=" + std::to_string(hits) + " (exception " + std::to_string(exceptions) +
           ") junk=" + std::to_string(junk) + " silent=" + std::to_string(silent));
    if (hits == 0 && junk == 0) {
        L.Emit("# 全静默：①这个口没接这台设备 ②参数不对（旧 COM3 = 9600-8-N-1，旧 COM1 = 9600-8-N-1）");
        L.Emit("#            ③旧程序还占着这个口 ④485 转换器没上电/接线反");
    }
    L.Emit("# log saved: " + L.path);
    return hits > 0 ? 0 : 4;
}

// ---------------------------------------------------------------------------
// 2c. Report CSV (--rpt-csv): poll the PLC for N seconds and write the 17-column
//     data\rpt_*.csv the report template pastes into its 原始数据 sheet. Read only.
//     Water/heat columns follow the site rule: a usable water pair wins, otherwise
//     the old program's own numbers are reproduced so a report can still be built.
// ---------------------------------------------------------------------------
int RunRptCsv(const std::string& cfgHint, int seconds, int intervalMs,
              const std::string& outPath) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    std::string err;
    if (!CoreEngine::Instance().Start(cfgPath, err)) {
        std::cerr << "core start failed: " << err << "\n";
        return 3;
    }

    const double minDelta = static_cast<double>(root.get("report").get("min_delta_c").asInt(0));
    util::EnsureDirUtf8(ExeDir() + "\\data");
    const std::string path = outPath.empty()
                                 ? ExeDir() + "\\data\\rpt_" + TimeTag() + ".csv"
                                 : outPath;

    std::cout << "# report CSV (read only)\n";
    std::cout << "# config : " << cfgPath << "\n";
    std::cout << "# file   : " << path << "\n";
    std::cout << "# rows   : " << seconds << " x " << intervalMs << " ms, water delta >= "
              << minDelta << " degC counts as real\n";

    int rows = 0;
    for (int s = 0; seconds <= 0 || s < seconds; ++s) {
        device::DeviceSnapshot snap;
        CoreEngine::Instance().Device().Poll(snap);
        CoreEngine::Instance().Flow().AnnotateModbus(snap);
        report::RptRow row = report::FromSnapshot(snap, CoreEngine::Instance().Ini(), s, minDelta);
        if (!report::Append(path, row, err)) {
            std::cerr << err << "\n";
            break;
        }
        ++rows;
        char line[256];
        std::snprintf(line, sizeof(line),
                      "  t=%3d  T1..T7=%.1f %.1f %.1f %.1f %.1f %.1f %.1f  water %.2f/%.2f (%s)  W=%.1f",
                      s, row.tc[0], row.tc[1], row.tc[2], row.tc[3], row.tc[4], row.tc[5], row.tc[6],
                      row.waterIn, row.waterOut, row.realWater ? "real" : "fallback", row.heatW);
        std::cout << line << "\n";
        if (intervalMs > 0) Sleep(static_cast<DWORD>(intervalMs));
    }

    std::cout << "# rows written: " << rows << " -> " << path << "\n";
    return rows > 0 ? 0 : 4;
}

// ---------------------------------------------------------------------------
// 2d. Report from a report CSV (--report). Same cell map as the old
//     Form1D.cs:1900..1964 button: fill 检测报告.xlsx Sheets(2)=原始数据 at A2,
//     write the summary cells into Sheets(1)=试验报告, SaveAs under a new name.
//     The fill itself runs in config\make_report.ps1 through Excel COM (Office is
//     installed on the bench PC, same route the old program used).
// ---------------------------------------------------------------------------
int RunReport(const std::string& cfgHint, const std::string& csvIn,
              const std::string& outIn, const std::string& tplIn) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    const std::string csv = csvIn.empty() ? report::NewestRptCsv(ExeDir() + "\\data") : csvIn;
    std::cout << "# report\n";
    std::cout << "# config : " << cfgPath << "\n";
    std::cout << "# csv     : " << (csv.empty() ? "(newest rpt_*.csv)" : csv) << "\n";

    std::string written, err;
    const int rc = report::BuildExcel(ExeDir(), csv, outIn, tplIn, written, err);
    if (rc != 0) {
        std::cerr << err << "\n";
        return rc;
    }
    std::cout << "# report written: " << written << "\n";
    return 0;
}

// ---------------------------------------------------------------------------
// 3. PLC DM sweep: reads DM0..DM2047 in 50-word blocks, prints only non-zero
//    words, with three candidate scalings so the site can eyeball which one is
//    physical (e.g. 2221 -> 22.21 degC at /100).
// ---------------------------------------------------------------------------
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
// 4. CIO bit sweep: the only way to see the burner's dry contacts (A-A alarm),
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
    L.Emit("# note   : 200~203 通常是内置模拟量输入；燃烧器 A-A 报警干接点若接进 PLC");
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

// ---------------------------------------------------------------------------
// 5. Built-in analog inputs: raw word + two candidate conversions, so the
//    "4016 is 40.16 bar or 4 mA" argument ends with numbers instead of opinions.
// ---------------------------------------------------------------------------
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
// 6. CSV integrity: header identical, idx continuous, timestamps monotonic.
// ---------------------------------------------------------------------------
int ProbeCsvCheck(const std::string& cfgHint) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadConfigRoot(cfgHint, root, cfgPath)) return 2;

    ProbeLog L;
    L.Open("probe_csvcheck");
    const std::string dataDir = ResolveDir(root, "data_dir", "data");

    L.Emit("# CSV integrity check");
    L.Emit("# dir    : " + dataDir);

    std::vector<std::string> files;
    for (const auto& f : util::ListDirUtf8(dataDir)) {
        const size_t slash = f.find_last_of("\\/");
        const std::string name = slash == std::string::npos ? f : f.substr(slash + 1);
        if (name.rfind("acq_", 0) == 0 && name.size() > 4 && name.substr(name.size() - 4) == ".csv")
            files.push_back(f);
    }
    if (files.empty()) { L.Emit("* no acq_*.csv in this directory"); return 4; }

    int bad = 0;
    for (const auto& path : files) {
        FILE* fp = util::FopenUtf8(path, "rb");
        if (!fp) { L.Emit("* cannot open: " + path); ++bad; continue; }
        std::string header;
        char buf[2048];
        long long rows = 0, idxGap = 0, tsBack = 0, alarms = 0, parseErr = 0, extraHeader = 0;
        long long lastIdx = -1, lastTs = -1;
        while (std::fgets(buf, sizeof(buf), fp)) {
            const std::string line = buf;
            if (line.size() < 3) continue;
            if (line.rfind("idx,", 0) == 0) {          // repeated header (older build)
                if (header.empty()) header = line;
                else ++extraHeader;
                continue;
            }
            ++rows;
            // The 15 columns are fixed: 0 idx, 1 ts, 9 alarm. alarm_text never
            // contains a comma (it is an enum text), so a plain split is enough.
            std::vector<std::string> f;
            size_t start = 0;
            for (;;) {
                const size_t c = line.find(',', start);
                if (c == std::string::npos) { f.push_back(line.substr(start)); break; }
                f.push_back(line.substr(start, c - start));
                start = c + 1;
            }
            if (f.size() < 10) { ++parseErr; continue; }
            long long idx = -1, ts = -1;
            try { idx = std::stoll(f[0]); } catch (...) { ++parseErr; }
            try { ts = std::stoll(f[1]); } catch (...) {}
            if (idx >= 0 && lastIdx >= 0 && idx != lastIdx + 1) ++idxGap;
            if (ts >= 0 && lastTs >= 0 && ts < lastTs) ++tsBack;
            if (f[9] == "1") ++alarms;
            lastIdx = idx;
            lastTs = ts;
        }
        std::fclose(fp);

        const size_t slash = path.find_last_of("\\/");
        const std::string name = slash == std::string::npos ? path : path.substr(slash + 1);
        char line[512];
        std::snprintf(line, sizeof(line),
                      "%-30s rows=%-6lld MB=%7.2f idxGap=%-4lld tsBack=%-3lld alarmRows=%-6lld "
                      "parseErr=%-3lld dupHeader=%-2lld",
                      name.c_str(), rows, util::FileSizeUtf8(path) / 1048576.0,
                      idxGap, tsBack, alarms, parseErr, extraHeader);
        L.Emit(line);
        if (idxGap > 0 || tsBack > 0 || parseErr > 0) ++bad;
    }
    L.Emit("");
    L.Emit("# files with problems: " + std::to_string(bad) + " / " + std::to_string(files.size()));
    L.Emit("# log saved: " + L.path);
    return bad == 0 ? 0 : 4;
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

// ---------------------------------------------------------------------------
// 8. Probe state: which entries the site already confirmed. Batch mode skips
//    those and runs only the open ones; single entries stay runnable by hand.
// ---------------------------------------------------------------------------
const char* const kProbeStateName = "probe_state.txt";

struct ProbeStateRow {
    std::string status;   // confirmed / failed
    std::string when;
    std::string note;
};

std::string ProbeStatePath() { return ExeDir() + "\\logs\\" + kProbeStateName; }

std::map<std::string, ProbeStateRow> LoadProbeState() {
    std::map<std::string, ProbeStateRow> out;
    FILE* fp = util::FopenUtf8(ProbeStatePath(), "rb");
    if (!fp) return out;
    char buf[512];
    while (std::fgets(buf, sizeof(buf), fp)) {
        std::string line = buf;
        if (line.rfind("#", 0) == 0) continue;
        while (!line.empty() && (line.back() == '\r' || line.back() == '\n')) line.pop_back();
        if (line.empty()) continue;
        std::vector<std::string> f;
        size_t start = 0;
        for (;;) {
            const size_t bar = line.find('|', start);
            if (bar == std::string::npos) { f.push_back(line.substr(start)); break; }
            f.push_back(line.substr(start, bar - start));
            start = bar + 1;
        }
        if (f.size() < 3) continue;
        out[f[0]] = ProbeStateRow{f[1], f[2], f.size() > 3 ? f[3] : std::string()};
    }
    std::fclose(fp);
    return out;
}

bool SaveProbeState(const std::map<std::string, ProbeStateRow>& st) {
    util::EnsureDirUtf8(ExeDir() + "\\logs");
    FILE* fp = util::FopenUtf8(ProbeStatePath(), "wb");
    if (!fp) return false;
    std::fprintf(fp, "# key|status|when|note   (confirmed = 已确认无误，批量时跳过)\r\n");
    for (const auto& kv : st) {
        std::fprintf(fp, "%s|%s|%s|%s\r\n", kv.first.c_str(), kv.second.status.c_str(),
                     kv.second.when.c_str(), kv.second.note.c_str());
    }
    std::fclose(fp);
    return true;
}

std::string NowStamp() {
    std::time_t t = std::time(nullptr);
    std::tm tmv{};
    localtime_s(&tmv, &t);
    char buf[32] = {0};
    std::strftime(buf, sizeof(buf), "%Y-%m-%d %H:%M", &tmv);
    return buf;
}

void SetProbeState(const std::string& key, const std::string& status, const std::string& note) {
    auto st = LoadProbeState();
    st[key] = ProbeStateRow{status, NowStamp(), note};
    SaveProbeState(st);
}

int PrintProbeState() {
    const auto st = LoadProbeState();
    std::cout << "probe state: " << ProbeStatePath() << "\n";
    if (st.empty()) std::cout << "  (empty - 所有探针都会在批量里重新执行)\n";
    for (const auto& kv : st)
        std::cout << "  " << kv.first << "  " << kv.second.status << "  "
                  << kv.second.when << "  " << kv.second.note << "\n";
    return 0;
}

// --- registry --------------------------------------------------------------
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

struct ProbeEntry {
    const char* key;
    const char* title;
    int (*run)(const std::string&);
    bool manual;   // true = 不进批量巡检，只能 --probe <key> 手动跑
};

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
} // namespace

// CppService.exe is a headless harness around the same in-process engine the
// WPF client uses (CoreEngine in CommonLib.dll). The production path is WPF ->
// CommonLib.dll; this EXE exists for commissioning without a GUI.
int wmain(int argc, wchar_t** argv) {
    SetConsoleOutputCP(CP_UTF8);
    std::vector<std::string> args;
    for (int i = 1; i < argc; ++i) {
        const std::wstring w(argv[i]);
        std::string ascii;
        const int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()),
                                          nullptr, 0, nullptr, nullptr);
        ascii.resize(static_cast<size_t>(n > 0 ? n : 0));
        if (n > 0) WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()),
                                       &ascii[0], n, nullptr, nullptr);
        args.push_back(ascii);
    }
    // 配置路径写在命令前面也允许：CppService.exe <cfg.json> --snapshot。
    // 旧实现只把 args[0] 当命令看，这种写法匹配不到任何分支，会静默落进"跑服务"的
    // 死循环——命令行上表现就是"结果打完不退出"。把配置参数挪到末尾即可。
    if (args.size() > 1 && args[0].size() > 5 &&
        args[0].compare(args[0].size() - 5, 5, ".json") == 0) {
        const std::string cfgArg = args[0];
        args.erase(args.begin());
        args.push_back(cfgArg);
    }

    const std::string arg1 = args.empty() ? std::string() : args[0];
    std::string cfgPath;
    for (const auto& a : args) {
        if (a.size() > 5 && a.compare(a.size() - 5, 5, ".json") == 0) cfgPath = a;
    }

    if (arg1 == "--help" || arg1 == "-h" || arg1 == "/?") {
        std::cout <<
            "AeroFuelDetect CppService / CommonLib core\n"
            "\n"
            "Usage:\n"
            "  CppService                 run the engine headless (same code WPF loads)\n"
            "  CppService --selftest      offline protocol/JSON self test (no serial I/O)\n"
            "  CppService --frames        print the Host Link frames for every action\n"
            "  CppService --modbus-probe  read the Ethernet I/O modules once (raw + engineering)\n"
            "  CppService --trend         print the chart series source (legacy CSV or simulated)\n"
            "  CppService --ports         enumerate COM ports and exit\n"
            "  CppService --plc-dm-read [addr] [count] [--timeout ms]\n"
            "                             READ ONLY: one Host Link frame, prints the word table\n"
            "                             addr/count are HEX ('0100' = DM256, not D100), default 0000 / 50\n"
            "  CppService --modbus-tcp-read [--seconds N] [--interval ms]\n"
            "                             READ ONLY: .11/.12 modules once, or polled for N s (max 600)\n"
            "  CppService --soak [--minutes N]\n"
            "                             READ ONLY: keep acquiring for N minutes (CSV rolls by size)\n"
            "  CppService --auto-flows    print the automation flow table (config\\auto_flows.json)\n"
            "  CppService --auto <ID> [--seconds N]\n"
            "                             run one automation flow headless; Ctrl+C = 外部强制停止\n"
            "                             (same code path as the UI stop button)\n"
            "  CppService --act <NAME> [--args json]\n"
            "                             ONE SHOT: sends exactly one action frame, then exits, and\n"
            "                             prints the matching stop command (OUT1_ON -> OUT1_OFF)\n"
            "  CppService --plc-dm-write <addrHex> <value> --yes\n"
            "                             ONE SHOT: exactly one write frame (needs --yes)\n"
            "  CppService --diag          print exe/config/log/data paths, limits, ports, file sizes\n"
            "  CppService --rtu-probe [--port COMx] [--baud 9600] [--slaves 1-8] [--timeout ms]\n"
            "                             READ ONLY: fc03/fc04 sweep over the old frames and the\n"
            "                             service.json maps, prints every answer, skips silence\n"
            "  CppService --replay [--set com1|form2|form2x|legacy|hostlink|analog|adam|all]\n"
            "                     [--hex \"01 03 00 00 00 02 C4 38\"] [--port COMx] [--base analog|plc]\n"
            "                     [--baud b] [--databits n] [--parity N|E|O] [--stopbits 1|2]\n"
            "                     [--timeout ms] [--gap ms]\n"
            "                             READ ONLY: 原样重放字节（CRC 不重算），逐帧打 TX/RX/耗时\n"
            "                             set=legacy(默认) 旧工程 11 帧；hostlink 新工程轮询帧；\n"
            "                             analog 五个 485 模块；adam 研华 ASCII；--hex 手打任意帧\n"
            "  CppService --rpt-csv [--seconds N] [--interval ms] [--out path]\n"
            "                             READ ONLY: 采集 N 秒，写 data\\rpt_*.csv（17 列，与报告模板同序）\n"
            "                             水温两路有效且温差够就写真值，否则回退旧工程那套假值\n"
            "  CppService --report [--csv path] [--out xlsx] [--template xlsx]\n"
            "                             用 Excel 填 检测报告.xlsx 并另存（单元格表同旧工程 Form1D）\n"
            "\n"
            "  ---- 探针套件（全部只读，批量里没有任何写帧）-------------------------------\n"
            "  CppService --probe-all [--force]\n"
            "                             BATCH: 只跑还没被确认的探针；已确认的跳过\n"
            "                             (--force 把已确认的也重跑一遍)\n"
            "  CppService --probe <key>   单项手动重跑（不看确认状态）\n"
            "  CppService --probe-state   打印每条探针的确认状态 / 时间 / 结论\n"
            "  CppService --probe-confirm <key> | --probe-unconfirm <key>\n"
            "                             人工把某条探针标记为已确认 / 重新待查\n"
            "  CppService --adam-ascii [--port COMx] [--baud b] [--slaves 1-15]\n"
            "                             READ ONLY: 研华 ASCII 模块识别（$AAM 名字 / #AA 通道）\n"
            "                             ADAM-4117/4118 出厂就是 ASCII，Modbus 帧问不出来\n"
            "  CppService --rtu-scan [--full] [--port COMx] [--slaves 1-20] [--timeout ms]\n"
            "                             READ ONLY: 波特率/校验/站号全扫，抓 485 上的从站\n"
            "  CppService --plc-scan [--from 0] [--to 2048]\n"
            "                             READ ONLY: DM 全扫，只打印非零字 + 三种候选换算\n"
            "  CppService --plc-io [--from 0] [--to 256]\n"
            "                             READ ONLY: CIO 位区，燃烧器干接点/限位/回读就在这\n"
            "  CppService --plc-ai        READ ONLY: 内置模拟量 raw + 0-10V / 4-20mA 两套换算\n"
            "  CppService --csv-check     READ ONLY: CSV 表头/行号/时间戳自检\n"
            "  CppService --interlock     READ ONLY: DM36/DM38 联锁位摘要\n"
            "  CppService --watch [--interval ms] [--seconds N]\n"
            "                             READ ONLY: 单行原地刷新 T1/T2/压力/流量/报警\n"
            "  CppService --io-on  <NAME> --yes\n"
            "  CppService --io-off <NAME> --yes\n"
            "                             ONE SHOT each: 一条命令只发一帧然后退出。ON 与 OFF 是人\n"
            "                             手动分成两条敲的，程序不会替你补另一半。--act 是同一个\n"
            "                             行为的通用入口（可带 --args）。\n"
            "  Device commands are single-shot by design; only the read-only ones accept polling.\n"
            "  Rule: 写寄存器的指令永不自动执行（批量探针/采集轮询/时序里都没有写帧）。\n"
            "  Probes also write <exe dir>\\logs\\probe_*.log for sending back.\n"
            "  CppService <cfg>           start with an explicit config file\n"
            "\n"
            "Config default: <exe dir>\\config\\service.json\n"
            "WPF path: it loads CommonLib.dll and calls Core_* directly (no IPC).\n";
        return 0;
    }
    if (arg1 == "--ports") {
        std::cout << "COM ports: " << platform::EnumeratePorts() << "\n";
        return 0;
    }
    if (arg1 == "--frames") {
        PrintFrameCookbook(cfgPath);
        return 0;
    }
    if (arg1 == "--modbus-probe") {
        return ProbeModbus(cfgPath);
    }
    if (arg1 == "--plc-dm-read") {
        unsigned addr = 0;
        unsigned count = 50;
        int timeout = 600;
        if (args.size() >= 2 && args[1].rfind("--", 0) != 0) addr = ParseHexOrDec(args[1], 0);
        if (args.size() >= 3 && args[2].rfind("--", 0) != 0) count = ParseHexOrDec(args[2], 50);
        std::string opt;
        if (OptValue(args, "--timeout", opt)) timeout = ParseIntOr(opt, 600);
        if (count == 0) count = 1;
        if (count > 50) {
            std::cout << "count clamped to 50 (one FA response carries 50 words)\n";
            count = 50;
        }
        return ProbePlcDm(cfgPath, addr, count, timeout);
    }
    if (arg1 == "--rtu-probe") {
        std::string portOv;
        std::string opt;
        int baudOv = 0;
        int slaveFrom = 1;
        int slaveTo = 8;
        int timeout = 500;
        if (OptValue(args, "--port", opt)) portOv = opt;
        if (OptValue(args, "--baud", opt)) baudOv = ParseIntOr(opt, 0);
        if (OptValue(args, "--timeout", opt)) timeout = ParseIntOr(opt, 500);
        if (OptValue(args, "--slaves", opt) || OptValue(args, "--slave", opt)) {
            const size_t dash = opt.find('-');
            if (dash == std::string::npos) {
                slaveFrom = slaveTo = ParseIntOr(opt, 1);
            } else {
                slaveFrom = ParseIntOr(opt.substr(0, dash), 1);
                slaveTo = ParseIntOr(opt.substr(dash + 1), 8);
            }
        }
        if (slaveFrom < 1) slaveFrom = 1;
        if (slaveTo > 247) slaveTo = 247;
        if (slaveTo < slaveFrom) slaveTo = slaveFrom;
        return ProbeRtu(cfgPath, portOv, baudOv, slaveFrom, slaveTo, timeout);
    }
    if (arg1 == "--replay") {
        ReplayOpts o;
        std::string opt;
        if (OptValue(args, "--set", opt)) o.set = opt;
        if (OptValue(args, "--port", opt)) o.port = opt;
        if (OptValue(args, "--base", opt)) o.base = opt;
        if (OptValue(args, "--baud", opt)) o.baud = ParseIntOr(opt, 0);
        if (OptValue(args, "--databits", opt)) o.dataBits = ParseIntOr(opt, 0);
        if (OptValue(args, "--stopbits", opt)) o.stopBits = ParseIntOr(opt, 0);
        if (OptValue(args, "--parity", opt) && !opt.empty())
            o.parity = static_cast<char>(std::toupper(static_cast<unsigned char>(opt[0])));
        if (OptValue(args, "--timeout", opt)) o.timeoutMs = ParseIntOr(opt, 500);
        if (OptValue(args, "--gap", opt)) o.gapMs = ParseIntOr(opt, 30);
        if (OptValue(args, "--hex", opt)) o.extraHex = opt;
        return ProbeReplay(cfgPath, o);
    }
    if (arg1 == "--rpt-csv") {
        std::string opt, out;
        int seconds = 60, interval = 1000;
        if (OptValue(args, "--seconds", opt)) seconds = ParseIntOr(opt, 60);
        if (OptValue(args, "--interval", opt)) interval = ParseIntOr(opt, 1000);
        if (OptValue(args, "--out", opt)) out = opt;
        if (seconds < 0) seconds = 0;
        if (interval < 100) interval = 100;
        return RunRptCsv(cfgPath, seconds, interval, out);
    }
    if (arg1 == "--report") {
        std::string opt, csv, out, tpl;
        if (OptValue(args, "--csv", opt)) csv = opt;
        if (OptValue(args, "--out", opt)) out = opt;
        if (OptValue(args, "--template", opt)) tpl = opt;
        return RunReport(cfgPath, csv, out, tpl);
    }
    // ---- 探针套件（只读；--io-pulse 除外）------------------------------------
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
    if (arg1 == "--adam-ascii") {
        std::string portOv, opt;
        int baud = 0, from = 1, to = 15, timeout = 250;
        if (OptValue(args, "--port", opt)) portOv = opt;
        if (OptValue(args, "--baud", opt)) baud = ParseIntOr(opt, 0);
        if (OptValue(args, "--timeout", opt)) timeout = ParseIntOr(opt, 250);
        if (OptValue(args, "--slaves", opt) || OptValue(args, "--slave", opt)) {
            const size_t dash = opt.find('-');
            if (dash == std::string::npos) from = to = ParseIntOr(opt, 1);
            else { from = ParseIntOr(opt.substr(0, dash), 1); to = ParseIntOr(opt.substr(dash + 1), 15); }
        }
        if (from < 1) from = 1;
        if (to > 255) to = 255;
        if (to < from) to = from;
        return ProbeAdamAscii(cfgPath, portOv, baud, from, to, timeout);
    }
    if (arg1 == "--rtu-scan") {
        std::string portOv, opt;
        int from = 1, to = 20, timeout = 150;
        if (OptValue(args, "--port", opt)) portOv = opt;
        if (OptValue(args, "--timeout", opt)) timeout = ParseIntOr(opt, 150);
        if (OptValue(args, "--slaves", opt) || OptValue(args, "--slave", opt)) {
            const size_t dash = opt.find('-');
            if (dash == std::string::npos) from = to = ParseIntOr(opt, 1);
            else { from = ParseIntOr(opt.substr(0, dash), 1); to = ParseIntOr(opt.substr(dash + 1), 20); }
        }
        if (from < 1) from = 1;
        if (to > 247) to = 247;
        if (to < from) to = from;
        return ProbeRtuSweep(cfgPath, portOv, from, to, timeout, !HasFlag(args, "--full"));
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
    if (arg1 == "--csv-check") {
        return ProbeCsvCheck(cfgPath);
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
            char line[512];
            std::snprintf(line, sizeof(line),
                          "t1=%8.2f t2=%7.2f p=%8.2f f=%9.2f plc=%s alarm=%s  %-40s",
                          snap.get("t1").asDouble(), snap.get("t2").asDouble(),
                          snap.get("pressure").asDouble(), snap.get("flow").asDouble(),
                          snap.get("plc_ok").asBool(true) ? "ok  " : "FAIL",
                          snap.get("alarm").asBool(false) ? "ON " : "off",
                          snap.get("alarm_text").asString("").c_str());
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
                              "t1=%8.2f t2=%7.2f p=%8.2f f=%9.2f plc=%s alarm=%s  %-40s",
                              snap.get("t1").asDouble(), snap.get("t2").asDouble(),
                              snap.get("pressure").asDouble(), snap.get("flow").asDouble(),
                              snap.get("plc_ok").asBool(true) ? "ok  " : "FAIL",
                              snap.get("alarm").asBool(false) ? "ON " : "off",
                              snap.get("alarm_text").asString("").c_str());
                std::printf("\r%s", line);
                std::fflush(stdout);
            }
            std::printf("\n");
            CloseHandle(g_stopEvent);
        }
        CoreEngine::Instance().Stop();
        return 0;
    }
    // ---- 操作设备类 -----------------------------------------------------------------
    // 现场口径（2026-12-01 定稿）：
    //   1) 写下位机的指令**绝不自动执行**——批量探针、采集轮询、定时器里没有任何写帧；
    //   2) 人工敲命令可以写，一条命令只发一帧，ON 与 OFF 必须分成两条独立命令；
    //   3) 探针为了查明问题可以发"绝对安全"的写（例如把读到的原值写回原处），
    //      但这类写也必须是人敲出来的，且要带 --yes。
    // `--io-pulse`（一帧 ON + 睡 ms + 一帧 OFF）因为"程序替你把机构关了"违反第 2 条，
    // 已拆成 --io-on / --io-off 两条。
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
        // Core_Action 的返回值只表示"调用走通"，写帧成败在 data.action_code 里（0=成功）。
        int actionCode = 0;
        {
            jsonx::Value v;
            if (jsonx::parse(buf, v)) actionCode = static_cast<int>(v.get("data").get("action_code").asInt(0));
        }
        std::cout << "  verdict: " << (actionCode == 0 ? "写帧成功" : "写帧失败（action_code=" + std::to_string(actionCode) + "）") << "\n";
        if (wantOn) std::cout << "manual stop: CppService --io-off " << args[1] << " --yes\n";
        else        std::cout << "manual redo: CppService --io-on  " << args[1] << " --yes\n";
        std::cout << "（程序不会替你发另一半，ON/OFF 一律人工分两条敲）\n";
        CoreEngine::Instance().Stop();
        return actionCode == 0 ? 0 : 4;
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
    if (arg1 == "--plc-dm-write") {
        if (args.size() < 4) {
            std::cerr << "usage: --plc-dm-write <addrHex> <value> --yes\n";
            return 2;
        }
        if (!HasFlag(args, "--yes")) {
            std::cerr << "refused: writing to the PLC needs an explicit --yes\n"
                         "example: --plc-dm-write 0096 0001 --yes\n";
            return 2;
        }
        const unsigned addr = ParseHexOrDec(args[2], 0xFFFFFFFFu);
        const unsigned value = ParseHexOrDec(args[3], 0xFFFFFFFFu);
        if (addr == 0xFFFFFFFFu || value == 0xFFFFFFFFu) {
            std::cerr << "addr/value must be hex or decimal numbers\n";
            return 2;
        }
        return PlcWriteOnce(cfgPath, addr, value, 600);
    }
    // ---- 只读类：允许轮询 -----------------------------------------------------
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
            const jsonx::Value& mb = snap.get("modbus");
            std::printf("t=%5.1fs mb_ok=%d pt1=%8.2f press=%7.2f flow=%8.2f alarm=%d\n",
                        (i + 1) * interval / 1000.0,
                        static_cast<int>(mb.get("ok").asBool(false)),
                        mb.get("values").get("pt1").asDouble(),
                        snap.get("pressure").asDouble(),
                        snap.get("flow").asDouble(),
                        static_cast<int>(snap.get("alarm").asBool(false)));
            std::fflush(stdout);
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
            std::printf("[%2d/%2d min] t1=%7.2f t2=%7.2f p=%7.2f f=%8.2f alarm=%d %s\n",
                        m + 1, minutes,
                        snap.get("t1").asDouble(), snap.get("t2").asDouble(),
                        snap.get("pressure").asDouble(), snap.get("flow").asDouble(),
                        static_cast<int>(snap.get("alarm").asBool(false)),
                        snap.get("alarm_text").asString("").c_str());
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
        const std::string ini = ExeDir() + "\\config\\IniSetting.ini";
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
    if (arg1 == "--selftest") {
        return RunSelfTest(cfgPath);
    }

    // 未知的 --xxx 不再静默落进"headless 服务"，否则命令行上看着就是卡住不退出。
    if (!arg1.empty() && arg1.rfind("--", 0) == 0) {
        std::cerr << "unknown option: " << arg1 << "  (run with --help)\n";
        return 2;
    }

    std::string err;
    if (!CoreEngine::Instance().Start(cfgPath, err)) {
        std::cerr << "core start failed: " << err << "\n";
        return 3;
    }

    g_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    SetConsoleCtrlHandler(ConsoleCtrlHandler, TRUE);
    std::cout << "\nCore running (headless). Press Ctrl+C to stop.\n" << std::flush;

    WaitForSingleObject(g_stopEvent, INFINITE);
    CoreEngine::Instance().Stop();
    util::Logger::Instance().Shutdown();
    CloseHandle(g_stopEvent);
    return 0;
}
