// tools/tool_common.cpp — 所有模块共用的小工具（参数解析、路径、日志戳、配置根）。
#include "tools/tools.h"

namespace afd {
HANDLE g_stopEvent = nullptr;
bool g_allowRawWrite = false;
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
bool LoadBundleRoot(const std::string& cfgHint, jsonx::Value& root, std::string& cfgPath, std::ostream& os) {
    cfgPath = cfgHint.empty() ? config::DefaultCorePath() : cfgHint;
    std::string err;
    if (!config::LoadBundle(cfgPath, root, err)) { os << err << "\n"; return false; }
    return true;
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
std::string DmWordHint(unsigned dm) {
    if (dm <= 9) return "T" + std::to_string(dm + 1) + " (thermocouple, x0.1 C)";
    if (dm == 12) return "water-in temperature (x0.01 C)";
    if (dm == 14) return "water-out temperature (x0.01 C)";
    if (dm == 16) return "liquid temperature (x0.01 C)";
    if (dm == 31) return "stop test / return home (001F -> DM31)";
    if (dm == 24) return "limit bits (D0024, decimal address 24)";
    if (dm == 26) return "output readback (D0026, decimal address 26)";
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
bool HasFlag(const std::vector<std::string>& args, const std::string& key) {
    for (const auto& a : args) if (a == key) return true;
    return false;
}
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
    return LoadBundleRoot(cfgHint, root, cfgPath, std::cerr);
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
const char* const kProbeStateName = "probe_state.txt";


std::string ProbeStatePath() { return ExeDir() + "\\Engine\\logs\\" + kProbeStateName; }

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
    util::EnsureDirUtf8(ExeDir() + "\\Engine\\logs");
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
void PrintHelp() {
        std::cout <<
            "AeroFuelDetect CppService / CommonLib core\n"
            "\n"
            "Usage:\n"
            "  CppService                 run the engine headless (same code WPF loads)\n"
            "  CppService --selftest      offline protocol/JSON self test (no serial I/O)\n"
            "  CppService --frames        print the Host Link frames for every action\n"
            "  CppService --modbus-probe  read the Ethernet I/O modules once (raw + engineering)\n"
            "  CppService --ports         enumerate COM ports and exit\n"
            "  CppService --plc-dm-read [addr] [count] [--timeout ms]\n"
            "                             READ ONLY: one Host Link frame, prints the word table\n"
            "                             addr/count are HEX ('0100' = DM256, not D100), default 0000 / 50\n"
            "  CppService --dm-map [--timeout ms]\n"
            "                             READ ONLY: reads A/B/D/E/G blocks, prints the 12 thermocouple\n"
            "                             channels, weighted words, AI200..203 (range from D0258),\n"
            "                             exec flags/steps, position flags, coordinates, pulse params;\n"
            "                             saves Engine\\logs\\dm_map_<time>.log and .csv\n"
            "  CppService --modbus-tcp-read [--seconds N] [--interval ms]\n"
            "                             READ ONLY: .11/.12 modules once, or polled for N s (max 600)\n"
            "  CppService --soak [--minutes N]\n"
            "                             READ ONLY: keep acquiring for N minutes (no file is written)\n"
            "                             (same code path as the UI stop button)\n"
            "  CppService --allow-raw-write <command...>\n"
            "                             诊断用：允许 cmd=write/batch 和旧 ALabel10a 直写；\n"
            "                             默认关闭，正常按钮/UI 永远走动作名白名单\n"
            "  CppService --act <NAME> [--args json]\n"
            "                             ONE SHOT: sends exactly one action frame, then exits, and\n"
            "                             prints the matching stop command (OUT1_ON -> OUT1_OFF)\n"
            "  CppService --allow-raw-write --plc-dm-write <addrHex> <value> --yes\n"
            "                             ONE SHOT: exactly one raw write frame (needs both flags)\n"
            "  CppService --diag          print exe/config/log/data paths, limits, ports, file sizes\n"
            "  CppService --rtu-probe [--port COMx] [--baud 9600] [--slaves 1-8] [--timeout ms]\n"
            "                             READ ONLY: fc03/fc04 sweep over the old frames and the\n"
            "                             modbus.json maps, prints every answer, skips silence\n"
            "  CppService --replay [--set com1|form2|form2x|legacy|hostlink|analog|adam|all]\n"
            "                     [--hex \"01 03 00 00 00 02 C4 38\"] [--port COMx] [--base analog|plc]\n"
            "                     [--baud b] [--databits n] [--parity N|E|O] [--stopbits 1|2]\n"
            "                     [--timeout ms] [--gap ms]\n"
            "                             READ ONLY: 原样重放字节（CRC 不重算），逐帧打 TX/RX/耗时\n"
            "                             set=legacy(默认) 旧工程 11 帧；hostlink 新工程轮询帧；\n"
            "                             analog 五个 485 模块；adam 研华 ASCII；--hex 手打任意帧\n"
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
            "  CppService --interlock     READ ONLY: DM36/DM38 联锁位摘要\n"
            "  CppService --watch [--interval ms] [--seconds N]\n"
            "                             READ ONLY: 单行原地刷新 T1/T2/压力/流量/plc\n"
            "  CppService --io-on  <NAME> --yes\n"
            "  CppService --io-off <NAME> --yes\n"
            "                             ONE SHOT each: 一条命令只发一帧然后退出。ON 与 OFF 是人\n"
            "                             手动分成两条敲的，程序不会替你补另一半。--act 是同一个\n"
            "                             行为的通用入口（可带 --args）。\n"
            "  Device commands are single-shot by design; only the read-only ones accept polling.\n"
            "  Rule: 写寄存器的指令永不自动执行（批量探针/采集轮询/时序里都没有写帧）。\n"
            "  Probes also write <bin>\\Engine\\logs\\probe_*.log for sending back.\n"
            "  CppService <cfg>           start with an explicit config file\n"
            "\n"
            "Config default: <exe dir>\\Engine\\config\\core.json\n"
            "WPF path: it loads CommonLib.dll and calls Core_* directly (no IPC).\n";
}

} // namespace afd