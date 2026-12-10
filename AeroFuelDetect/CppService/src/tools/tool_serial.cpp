// tools/tool_serial.cpp — 串口模块的测试入口与探针（Host Link / Modbus RTU / 研华 ASCII / 重放）。
#include "tools/tools.h"

namespace afd {
int ProbePlcDm(const std::string& cfgHint, unsigned addr, unsigned count, int timeoutMs) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadBundleRoot(cfgHint, root, cfgPath, std::cerr)) return 2;

    util::EnsureDirUtf8(util::EngineLogDir());
    const std::string logPath = util::JoinPath(util::EngineLogDir(), "probe_plc_" + TimeTag() + ".log");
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
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadBundleRoot(cfgHint, root, cfgPath, std::cerr)) return 2;

    util::EnsureDirUtf8(util::EngineLogDir());
    const std::string logPath = util::JoinPath(util::EngineLogDir(), "probe_rtu_" + TimeTag() + ".log");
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
std::string PairedStopAct(const std::string& act) {
    const std::string onSuffix = "_ON";
    if (act.size() > onSuffix.size() &&
        act.compare(act.size() - onSuffix.size(), onSuffix.size(), onSuffix) == 0) {
        return act.substr(0, act.size() - onSuffix.size()) + "_OFF";
    }
    if (act == "STOP_TEST") return act;                      // already the stop
    if (act == "OUT1_OFF" || act == "OUT2_OFF" || act == "OUT3_OFF")
        return act;                                          // already off
    return "STOP_TEST";                                      // any mode/start -> stop test
}
int PlcWriteOnce(const std::string& cfgHint, unsigned addr, unsigned value, int timeoutMs) {
    if (!g_allowRawWrite) {
        std::cerr << "refused: raw PLC write is diagnostic-only; add --allow-raw-write\n";
        return 2;
    }
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadBundleRoot(cfgHint, root, cfgPath, std::cerr)) return 2;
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

    util::EnsureDirUtf8(util::EngineLogDir());
    const std::string logPath = util::JoinPath(util::EngineLogDir(), "probe_write_" + TimeTag() + ".log");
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
        // 不要在这里加 D0024/D0026 的单字读帧。旧工程只发上面这一条 50 字块读，
        // 再从 Module1.strIncoming2B[24]/[26] 取状态字；单读一个字不是现场读法。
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
// ---- DM 五块全量读出与换算（只读诊断：A/B/D/E/G 各读一帧，落 log + csv）----
int DmMapProbe(const std::string& cfgHint, int timeoutMs) {
    jsonx::Value root;
    std::string cfgPath;
    if (!LoadBundleRoot(cfgHint, root, cfgPath, std::cerr)) return 2;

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

    util::EnsureDirUtf8(util::EngineLogDir());
    const std::string stamp = TimeTag();
    const std::string logPath = util::JoinPath(util::EngineLogDir(), "dm_map_" + stamp + ".log");
    const std::string csvPath = util::JoinPath(util::EngineLogDir(), "dm_map_" + stamp + ".csv");
    FILE* log = util::FopenUtf8(logPath, "wb");
    FILE* csv = util::FopenUtf8(csvPath, "wb");
    if (csv) {
        std::fputs("\xEF\xBB\xBF", csv);   // BOM，Excel 直接打开中文不乱码
        std::fprintf(csv, "block,addr_hex,addr_dec,raw_hex,raw_dec,meaning,value\r\n");
    }

    auto emit = [&](const std::string& line) {
        std::cout << line << "\n";
        if (log) std::fprintf(log, "%s%s\r\n", LogStamp().c_str(), line.c_str());
    };
    auto hex4 = [](unsigned v) {
        char b[8];
        std::snprintf(b, sizeof(b), "%04X", v & 0xFFFFu);
        return std::string(b);
    };
    auto row = [&](const std::string& blk, unsigned dm, unsigned raw,
                   const std::string& meaning, const std::string& value) {
        if (!csv) return;
        std::fprintf(csv, "%s,D%04X,%u,%s,%u,%s,%s\r\n",
                     blk.c_str(), dm, dm, hex4(raw).c_str(), raw & 0xFFFFu,
                     meaning.c_str(), value.c_str());
    };

    emit("# DM 全量读出与换算（只读诊断，不写 PLC）");
    emit("# config : " + cfgPath);
    emit("# port   : " + platform::SerialPort::Describe(cfg.serial));

    omron::HostLink link;
    std::string err;
    if (!link.Open(cfg, err)) {
        emit("* OPEN FAILED: " + err);
        emit("* check: COM2 exists, 38400-7E2, cable to the CP1H, other bench software closed");
        if (csv) std::fclose(csv);
        if (log) std::fclose(log);
        return 3;
    }

    struct Blk {
        std::string name;
        unsigned addr;
        unsigned count;
        std::vector<unsigned> w;
        bool ok = false;
        std::string endCode;
    };
    std::vector<Blk> blocks = {
        {"A", 0x0000, 50, {}, false, ""},
        {"B", 0x003C, 18, {}, false, ""},
        {"D", 0x006E, 8,  {}, false, ""},
        {"E", 0x008C, 13, {}, false, ""},
        {"G", 0x0258, 13, {}, false, ""},
    };
    int failCount = 0;
    for (auto& b : blocks) {
        const std::string frame = omron::BuildFinsReadFrame(cfg.unit, b.addr, b.count);
        omron::HostLinkResult r = link.FinsRead(b.addr, b.count);
        b.ok = r.ok;
        b.endCode = r.endCode;
        if (r.ok) b.w = link.LastWords();
        if (!r.ok) ++failCount;
        emit("# 块 " + b.name + "  起址 D" + hex4(b.addr) + "（十进制 " + std::to_string(b.addr) +
             "） 字数 " + std::to_string(b.count) + "  " + (r.ok ? "读回 OK" : "失败 endcode=" + b.endCode));
        emit("#   TX " + frame + omron::ComputeFcs(frame) + "*\\r");
        if (r.ok) {
            emit("#   RX " + util::frameToText(r.rx));
            for (size_t i = 0; i < b.w.size(); ++i) {
                const unsigned dm = b.addr + static_cast<unsigned>(i);
                row(b.name, dm, b.w[i], "raw", DmWordHint(dm));
            }
        }
    }
    link.Close();

    // 1) 十二路温度
    emit("");
    emit("== 1) 十二路温度 D0000~D000B（÷10 ℃，7FFF=断偶，8000=通道无效）==");
    if (blocks[0].ok && blocks[0].w.size() >= 12) {
        for (unsigned i = 0; i < 12; ++i) {
            const unsigned raw = blocks[0].w[i];
            std::string val;
            if (raw == 0x7FFFu) val = "断偶(7FFF)";
            else if (raw == 0x8000u) val = "无效(8000)";
            else {
                char b[40];
                std::snprintf(b, sizeof(b), "%+.1f ℃", static_cast<double>(raw) / 10.0);
                val = b;
            }
            emit("  D" + hex4(i) + "  原值 " + hex4(raw) + "(" + std::to_string(raw) + ")  " + val);
            row("A", i, raw, "温度÷10", val);
        }
    } else {
        emit("  (A 块未读回，跳过)");
    }

    // 2) 加权字拆位
    emit("");
    emit("== 2) 加权字 D000C / D000E / D0010 / D0012（四位十进制，1=通 2=断）==");
    if (blocks[0].ok) {
        const unsigned kW[4] = {12u, 14u, 16u, 18u};
        for (unsigned k = 0; k < 4; ++k) {
            const unsigned off = kW[k];
            if (blocks[0].w.size() <= off) continue;
            const unsigned raw = blocks[0].w[off];
            char buf[200];
            std::snprintf(buf, sizeof(buf), "  D%s  原值 %s(%u)   千位 %u / 百位 %u / 十位 %u / 个位 %u",
                          hex4(off).c_str(), hex4(raw).c_str(), raw,
                          (raw / 1000u) % 10u, (raw / 100u) % 10u, (raw / 10u) % 10u, raw % 10u);
            emit(buf);
            row("A", off, raw, "加权字拆位",
                std::to_string((raw / 1000u) % 10u) + std::to_string((raw / 100u) % 10u) +
                std::to_string((raw / 10u) % 10u) + std::to_string(raw % 10u));
        }
    }

    // 3) 内置 AI 200~203
    emit("");
    emit("== 3) 内置模拟量 AI200~203（D000D / D000F / D0011 / D0013）==");
    unsigned rangeWord = 0;
    if (blocks[4].ok && !blocks[4].w.empty()) rangeWord = blocks[4].w[0];
    emit("  G 块 D0258（十进制 600）量程字 = " + hex4(rangeWord) + "（十进制 " + std::to_string(rangeWord) +
         "） 低 16 位 nibble 从低到高依次对应 AI200..AI203");
    emit("  规则：nibble 0=±10V ((raw-6000)/600) / 1=0~10V (raw/1200) / 2=4~20mA (4+raw/750)；raw>12000 视为无效清 0");
    {
        const unsigned kAi[4] = {13u, 15u, 17u, 19u};
        for (unsigned i = 0; i < 4; ++i) {
            const unsigned off = kAi[i];
            if (!blocks[0].ok || blocks[0].w.size() <= off) continue;
            const unsigned raw = blocks[0].w[off];
            const unsigned nib = (rangeWord >> (4u * i)) & 0xFu;
            std::string val;
            if (raw > 12000u) {
                val = "超量程(raw=" + std::to_string(raw) + " > 12000) → 无效";
            } else if (nib == 0u) {
                char b[64];
                std::snprintf(b, sizeof(b), "%.2f V（±10V 档）", (static_cast<double>(raw) - 6000.0) / 600.0);
                val = b;
            } else if (nib == 1u) {
                char b[64];
                std::snprintf(b, sizeof(b), "%.2f V（0~10V 档）", static_cast<double>(raw) / 1200.0);
                val = b;
            } else if (nib == 2u) {
                char b[64];
                std::snprintf(b, sizeof(b), "%.2f mA（4~20mA 档）", 4.0 + static_cast<double>(raw) / 750.0);
                val = b;
            } else {
                val = "量程位 nibble=" + hex4(nib) + "（非 0/1/2，按资料无法定标，需现场核对 D0258）";
            }
            emit("  AI20" + std::to_string(i) + "  D" + hex4(off) + "  原值 " + hex4(raw) + "(" +
                 std::to_string(raw) + ")  nibble=" + hex4(nib) + "  " + val);
            row("A", off, raw, "AI20" + std::to_string(i), val);
        }
    }

    // 4) 控制字 / 执行标志 / 执行步
    emit("");
    emit("== 4) 控制字 / 执行标志 / 执行步 ==");
    if (blocks[0].ok && blocks[0].w.size() > 22) {
        const char* kCtrl[3] = {"风机 101.04", "点火 101.05", "磨油门 101.06"};
        for (unsigned i = 0; i < 3; ++i) {
            const unsigned off = 20u + i;
            const unsigned raw = blocks[0].w[off];
            const std::string val = (raw & 1u) ? "已输出(bit0=1)" : "未输出(bit0=0)";
            emit("  D" + hex4(off) + "  " + kCtrl[i] + "  原值 " + hex4(raw) + "  " + val);
            row("A", off, raw, std::string("控制字 ") + kCtrl[i], val);
        }
    }
    if (blocks[0].ok && blocks[0].w.size() > 34) {
        const unsigned flag = blocks[0].w[31];
        emit("  D" + hex4(31) + "  执行标志 = " + hex4(flag) + "(" + std::to_string(flag) + ")  " +
             (flag == 1u ? "有动作" : "无动作"));
        row("A", 31, flag, "执行标志", flag == 1u ? "有动作" : "无动作");
        const char* kStep[3] = {"温度位", "热流位", "样品位"};
        for (unsigned i = 0; i < 3; ++i) {
            const unsigned off = 32u + i;
            const unsigned raw = blocks[0].w[off];
            std::string val = std::to_string(raw);
            if (raw == 13u) val += "（到位/结束）";
            else if (raw >= 1u && raw <= 3u) val += "（走第 " + std::to_string(raw) + " 段）";
            else if (raw == 0u) val += "（空闲）";
            emit("  D" + hex4(off) + "  " + kStep[i] + "执行步 = " + val);
            row("A", off, raw, std::string(kStep[i]) + "执行步", val);
        }
    }

    // 5) 位置标志 / 点击触发
    emit("");
    emit("== 5) 位置标志 / 点击触发（E 块）==");
    if (blocks[3].ok && blocks[3].w.size() >= 13) {
        const char* kPos[3] = {"热电偶位 D008C", "热流计位 D008D", "样品位 D008E"};
        for (unsigned i = 0; i < 3; ++i) {
            const unsigned raw = blocks[3].w[i];
            std::string val = raw == 1u ? "到位(1)" : (raw == 0u ? "未到位(0)" : "异常值(" + std::to_string(raw) + ")");
            emit("  " + std::string(kPos[i]) + "  = " + val);
            row("E", 0x008Cu + i, raw, kPos[i], val);
        }
        const char* kClick[3] = {"温度位点击 D0096", "热流位点击 D0097", "样品位点击 D0098"};
        for (unsigned i = 0; i < 3; ++i) {
            const unsigned off = 10u + i;
            const unsigned raw = blocks[3].w[off];
            emit("  " + std::string(kClick[i]) + "  = " + std::to_string(raw));
            row("E", 0x008Cu + off, raw, kClick[i], std::to_string(raw));
        }
    }

    // 6) 坐标字
    emit("");
    emit("== 6) 坐标字 D006E~D0075（16 位有符号，真实脉冲 = 值 ×10）==");
    if (blocks[2].ok && blocks[2].w.size() >= 8) {
        for (unsigned i = 0; i < 8; ++i) {
            const unsigned raw = blocks[2].w[i];
            const int sv = static_cast<int>(raw & 0x8000u ? (raw | 0xFFFF0000u) : raw);
            const long long pulse = static_cast<long long>(sv) * 10;
            char b[96];
            std::snprintf(b, sizeof(b), "%+lld 脉冲（值 %d ×10）", pulse, sv);
            emit("  D" + hex4(0x006Eu + i) + "  原值 " + hex4(raw) + "  " + b);
            row("D", 0x006Eu + i, raw, "坐标×10", b);
        }
    }

    // 7) 脉冲参数与运动学估算
    emit("");
    emit("== 7) 脉冲参数（B 块 D003C~D004C）与运动学估算 ==");
    if (blocks[1].ok && blocks[1].w.size() >= 17) {
        auto w32 = [&](unsigned i) -> unsigned {
            return (blocks[1].w[i] & 0xFFFFu) | ((blocks[1].w[i + 1] & 0xFFFFu) << 16);
        };
        struct PortParam {
            const char* name;
            unsigned accIdx;
            unsigned decIdx;
            unsigned freqIdx;
            unsigned posIdx;
            unsigned startIdx;
        };
        const PortParam ports[2] = {
            {"端口1", 0, 1, 2, 4, 6},
            {"端口2", 10, 11, 12, 14, 16},
        };
        for (const auto& p : ports) {
            const unsigned acc = blocks[1].w[p.accIdx];
            const unsigned dec = blocks[1].w[p.decIdx];
            const unsigned freq = w32(p.freqIdx);
            const unsigned pos = w32(p.posIdx);
            const unsigned start = (blocks[1].w.size() > p.startIdx + 1) ? w32(p.startIdx) : 0u;
            emit("  " + std::string(p.name) + "  加速 " + std::to_string(acc) + " Hz/4ms  减速 " +
                 std::to_string(dec) + " Hz/4ms  目标 " + std::to_string(freq) + " Hz  起动 " +
                 std::to_string(start) + " Hz  位置 " + std::to_string(pos) + " 脉冲");
            row("B", 0x003Cu + p.accIdx, acc, std::string(p.name) + "加速率", std::to_string(acc));
            row("B", 0x003Cu + p.freqIdx, blocks[1].w[p.freqIdx], std::string(p.name) + "目标频率低字", std::to_string(freq));
            row("B", 0x003Cu + p.posIdx, blocks[1].w[p.posIdx], std::string(p.name) + "位置低字", std::to_string(pos));

            if (freq > start && acc > 0u) {
                const double slope = static_cast<double>(acc) * 250.0;        // Hz/4ms -> Hz/s
                const double decSlope = static_cast<double>(dec ? dec : acc) * 250.0;
                const double tAcc = (static_cast<double>(freq) - static_cast<double>(start)) / slope;
                const double tDec = (static_cast<double>(freq) - static_cast<double>(start)) / decSlope;
                const double pAcc = (static_cast<double>(start) + static_cast<double>(freq)) / 2.0 * tAcc;
                const double pDec = (static_cast<double>(start) + static_cast<double>(freq)) / 2.0 * tDec;
                const double pConst = static_cast<double>(pos) - pAcc - pDec;
                const double tConst = pConst > 0.0 ? pConst / static_cast<double>(freq) : 0.0;
                char b[260];
                std::snprintf(b, sizeof(b),
                              "    估算：加速 %.2f ms / %.0f 脉冲 → 匀速 %.2f ms / %.0f 脉冲 → 减速 %.2f ms / %.0f 脉冲，"
                              "总 %.1f ms。位置是脉冲数，换算 mm 还需导程与每转脉冲数。",
                              tAcc * 1000.0, pAcc, tConst * 1000.0, pConst > 0.0 ? pConst : 0.0,
                              tDec * 1000.0, pDec, (tAcc + tConst + tDec) * 1000.0);
                emit(b);
            }
        }
    } else {
        emit("  (B 块未读回，跳过)");
    }

    emit("");
    emit("# log : " + logPath);
    emit("# csv : " + csvPath);
    if (failCount > 0) emit("# 有 " + std::to_string(failCount) + " 个块读失败，endcode 见上");
    if (csv) std::fclose(csv);
    if (log) std::fclose(log);
    return failCount == 0 ? 0 : 4;
}

// ---- 串口模块 test main：只认串口/485 相关命令，其余返回 kNotMine ----
int TestMainSerial(const ToolCtx& c) {
    const auto& args = c.args;
    const std::string& arg1 = c.arg1;
    const std::string& cfgPath = c.cfgPath;
    if (arg1 == "--ports") {
        std::cout << "COM ports: " << platform::EnumeratePorts() << "\n";
        return 0;
    }
    if (arg1 == "--dm-map") {
        std::string opt;
        int timeout = 600;
        if (OptValue(args, "--timeout", opt)) timeout = ParseIntOr(opt, 600);
        return DmMapProbe(cfgPath, timeout);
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
    if (arg1 == "--plc-dm-write") {
        if (args.size() < 3) {
            std::cerr << "usage: --allow-raw-write --plc-dm-write <addrHex> <value> --yes\n";
            return 2;
        }
        if (!HasFlag(args, "--yes")) {
            std::cerr << "refused: writing to the PLC needs an explicit --yes\n"
                         "example: --allow-raw-write --plc-dm-write 0096 0001 --yes\n";
            return 2;
        }
        const unsigned addr = ParseHexOrDec(args[1], 0xFFFFFFFFu);
        const unsigned value = ParseHexOrDec(args[2], 0xFFFFFFFFu);
        if (addr == 0xFFFFFFFFu || value == 0xFFFFFFFFu) {
            std::cerr << "addr/value must be hex or decimal numbers\n";
            return 2;
        }
        return PlcWriteOnce(cfgPath, addr, value, 600);
    }
    return kNotMine;
}

} // namespace afd