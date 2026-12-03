#include "fuel_device.h"
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <sstream>
#include "util/logger.h"

namespace device {

using util::Logger;

long long NowMs() {
    return static_cast<long long>(
        std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::system_clock::now().time_since_epoch()).count());
}

static platform::SerialConfig ParseSerial(const jsonx::Value& v, const std::string& defaultPort) {
    platform::SerialConfig sc;
    sc.port = v.has("port") ? v.get("port").asString() : defaultPort;
    sc.baud = static_cast<int>(v.get("baud").asInt(9600));
    sc.dataBits = static_cast<int>(v.get("data_bits").asInt(7));
    const std::string parity = v.get("parity").asString("E");
    sc.parity = parity.empty() ? 'E' : static_cast<char>(std::toupper(static_cast<unsigned char>(parity[0])));
    sc.stopBits = static_cast<int>(v.get("stop_bits").asInt(2));
    sc.readTimeoutMs = static_cast<int>(v.get("timeout_ms").asInt(600));
    sc.writeTimeoutMs = static_cast<int>(v.get("write_timeout_ms").asInt(500));
    return sc;
}

bool FuelDevice::LoadConfig(const jsonx::Value& root, std::string& err) {
    raw_ = root;
    simulate_ = root.get("simulate").asBool(true);
    writeEnabled_ = root.get("write_enabled").asBool(true);
    sampleIntervalMs_ = static_cast<int>(root.get("sample_interval_ms").asInt(500));
    logDir_ = root.get("log_dir").asString("logs");
    dataDir_ = root.get("data_dir").asString("data");

    const jsonx::Value& plc = root.get("plc");
    plcCfg_.serial = ParseSerial(plc, "COM2");
    plcCfg_.unit = static_cast<int>(plc.get("unit").asInt(0));
    // 2026-12-02 现场：一帧读 50 字（227 字符回应）在 38400-7E2 上偶发超过 600 ms，
    // 单帧超时就直接判"通讯丢失"。超时抬到 1200 ms，重试保持"失败后再发一帧"。
    plcCfg_.responseTimeoutMs = static_cast<int>(plc.get("timeout_ms").asInt(1200));
    plcCfg_.retries = static_cast<int>(plc.get("retries").asInt(1));
    const std::string enc = plc.get("address_encoding").asString("hex");
    addrEncodingText_ = enc;
    plcCfg_.encoding = (enc == "bcd") ? omron::AddrEncoding::Bcd : omron::AddrEncoding::Hex;
    const std::string mode = plc.get("proto").asString("fins_fa");
    plcCfg_.mode = (mode == "cmode") ? omron::ProtoMode::CMode : omron::ProtoMode::FinsFa;

    plcPolls_.clear();
    const jsonx::Value& polls = plc.get("polls");
    for (size_t i = 0; i < polls.size(); ++i) {
        const jsonx::Value& p = polls.at(i);
        PlcPollConfig pc;
        pc.name = p.get("name").asString("poll" + std::to_string(i));
        pc.cmd = p.get("cmd").asString("RD");
        pc.addr = static_cast<unsigned int>(p.get("addr").asInt(0));
        pc.count = static_cast<unsigned int>(p.get("count").asInt(1));
        if (pc.count == 0) pc.count = 1;
        if (pc.count > 50) pc.count = 50;     // one FA frame carries 50 words
        plcPolls_.push_back(pc);
    }
    if (plcPolls_.empty()) plcPolls_.push_back({"block", "RD", 0x0000, 50});
    blockStart_ = plcPolls_.front().addr;

    plcWords_.clear();
    const jsonx::Value& wcfg = plc.get("words");
    for (size_t i = 0; i < wcfg.size(); ++i) {
        const jsonx::Value& w = wcfg.at(i);
        PlcWordConfig wc;
        wc.name = w.get("name").asString("w" + std::to_string(i));
        wc.index = static_cast<unsigned int>(w.get("index").asInt(static_cast<int>(i)));
        wc.scale = w.get("scale").asDouble(0.1);
        wc.offset = w.get("offset").asDouble(0.0);
        wc.unit = w.get("unit").asString("C");
        wc.decimals = static_cast<int>(w.get("decimals").asInt(1));
        plcWords_.push_back(wc);
    }

    const jsonx::Value& sw = plc.get("status_words");
    if (sw.has("output")) statusOutAddr_ = static_cast<unsigned int>(sw.get("output").asInt(0x0026));
    if (sw.has("limit")) statusLimitAddr_ = static_cast<unsigned int>(sw.get("limit").asInt(0x0024));

    const jsonx::Value& analog = root.get("analog");
    analogBusCfg_ = ParseSerial(analog, "COM1");
    analogModules_.clear();
    const jsonx::Value& mods = analog.get("modules");
    for (size_t i = 0; i < mods.size(); ++i) {
        const jsonx::Value& m = mods.at(i);
        AnalogModuleConfig mc;
        mc.name = m.get("name").asString("AI" + std::to_string(i));
        mc.slave = static_cast<int>(m.get("slave").asInt(1));
        mc.function = static_cast<int>(m.get("function").asInt(3));
        mc.start = static_cast<unsigned int>(m.get("start").asInt(0));
        mc.count = static_cast<unsigned int>(m.get("count").asInt(8));
        mc.enabled = m.get("enabled").asBool(true);
        analogModules_.push_back(mc);
    }

    channels_.clear();
    const jsonx::Value& chs = root.get("channels");
    for (size_t i = 0; i < chs.size(); ++i) {
        const jsonx::Value& c = chs.at(i);
        ChannelConfig cc;
        cc.name = c.get("name").asString("ch" + std::to_string(i));
        cc.module = c.get("module").asString("");
        cc.index = static_cast<int>(c.get("index").asInt(0));
        cc.rawLow = c.get("raw_low").asDouble(0.0);
        cc.engLow = c.get("eng_low").asDouble(0.0);
        cc.rawHigh = c.get("raw_high").asDouble(32767.0);
        cc.engHigh = c.get("eng_high").asDouble(100.0);
        cc.unit = c.get("unit").asString("");
        cc.decimals = static_cast<int>(c.get("decimals").asInt(2));
        cc.type = c.get("type").asString("int16");
        cc.enabled = c.get("enabled").asBool(true);
        channels_.push_back(cc);
    }

    const jsonx::Value& al = root.get("alarm");
    alarm_.enabled = al.get("enabled").asBool(true);
    alarm_.pressureMax = al.get("pressure_max").asDouble(1e9);
    alarm_.pressureMin = al.get("pressure_min").asDouble(-1e9);
    alarm_.temperatureMax = al.get("temperature_max").asDouble(1e9);
    alarm_.flowMax = al.get("flow_max").asDouble(1e9);

    if (simulate_)
        Logger::Instance().Info("CONFIG: simulate=true -> no physical serial I/O will be performed");
    (void)err;
    return true;
}

bool FuelDevice::Open() {
    std::lock_guard<std::mutex> lk(mu_);
    if (simulate_) {
        Logger::Instance().Info("FuelDevice open (simulation backend)");
        return true;
    }
    std::string e;
    lastOpenAttemptMs_ = NowMs();
    if (!plc_.Open(plcCfg_, e)) {
        lastOpenError_ = e;
        Logger::Instance().Error("PLC open failed: " + e +
                                 " (the polling loop keeps retrying; check COM2 exists and is not held by the old program)");
        return false;
    }
    lastOpenError_.clear();
    plc_.SetTraceCallback([](const std::string& s) { Logger::Instance().Trace("[PLC] " + s); });

    // The RS485 bus is only opened when at least one module is enabled; opening
    // COM1 for five disabled modules used to fail the whole device and mask the
    // real PLC problem behind a generic "device open failed".
    bool anyAnalog = false;
    for (const auto& m : analogModules_) {
        if (m.enabled) { anyAnalog = true; break; }
    }
    if (anyAnalog) {
        modbus::RtuConfig rc;
        rc.serial = analogBusCfg_;
        rc.responseTimeoutMs = analogBusCfg_.readTimeoutMs;
        if (!aiBus_.Open(rc, e)) {
            Logger::Instance().Error("Analog bus open failed: " + e + " (PLC path keeps running)");
        } else {
            aiBus_.SetTraceCallback([](const std::string& s) { Logger::Instance().Trace("[AI] " + s); });
            aiOpen_ = true;
        }
    } else {
        aiOpen_ = false;
        Logger::Instance().Info("Analog bus skipped: every RS485 module is enabled:false");
    }
    return true;
}

bool FuelDevice::EnsurePlcOpen(std::string& err) {
    if (simulate_) return true;
    if (plc_.IsOpen()) return true;
    const long long now = NowMs();
    if (now - lastOpenAttemptMs_ < 2000) {          // retry at most every 2 s
        err = lastOpenError_.empty() ? "COM2 not open" : lastOpenError_;
        return false;
    }
    lastOpenAttemptMs_ = now;
    std::string e;
    if (!plc_.Open(plcCfg_, e)) {
        lastOpenError_ = e;
        err = e;
        Logger::Instance().Warn("PLC reopen failed: " + e);
        return false;
    }
    lastOpenError_.clear();
    plc_.SetTraceCallback([](const std::string& s) { Logger::Instance().Trace("[PLC] " + s); });
    Logger::Instance().Info("PLC reopened ok (COM2) - link recovered without restarting the program");
    return true;
}

void FuelDevice::Close() {
    std::lock_guard<std::mutex> lk(mu_);
    plc_.Close();
    aiBus_.Close();
    aiOpen_ = false;
}

bool FuelDevice::IsOpen() const {
    if (simulate_) return true;
    return plc_.IsOpen();
}

double FuelDevice::ChannelValue(const ChannelConfig& ch,
                                const std::map<std::string, std::vector<int>>& moduleValues) const {
    auto it = moduleValues.find(ch.module);
    if (it == moduleValues.end()) return 0.0;
    if (ch.index < 0 || ch.index >= static_cast<int>(it->second.size())) return 0.0;

    if (ch.type == "float32") {
        // Two registers, high word first (Siemens U23/O61 COM module, big endian).
        if (ch.index + 1 >= static_cast<int>(it->second.size())) return 0.0;
        const unsigned int hi = static_cast<unsigned int>(it->second[ch.index] & 0xFFFF);
        const unsigned int lo = static_cast<unsigned int>(it->second[ch.index + 1] & 0xFFFF);
        const unsigned int bits = (hi << 16) | lo;
        float f = 0.0f;
        std::memcpy(&f, &bits, sizeof(f));
        return static_cast<double>(f);
    }

    double raw = 0.0;
    const int word = it->second[ch.index];
    if (ch.type == "uint16") {
        raw = static_cast<double>(word & 0xFFFF);
    } else {
        raw = static_cast<double>(static_cast<short>(word & 0xFFFF));
    }
    const double span = ch.rawHigh - ch.rawLow;
    if (std::fabs(span) < 1e-12) return ch.engLow;
    const double t = (raw - ch.rawLow) / span;
    return ch.engLow + t * (ch.engHigh - ch.engLow);
}

void FuelDevice::SimulatePoll(DeviceSnapshot& out) {
    const double t = static_cast<double>(out.ts) / 1000.0;
    out.valid = true;
    out.t1 = 25.0 + 2.2 * std::sin(t / 7.0);
    out.t2 = 24.3 + 1.6 * std::sin(t / 9.0 + 0.7);
    out.channels["t1"] = out.t1;
    out.channels["t2"] = out.t2;
    out.channels["pressure"] = 0.45 + 0.18 * std::sin(t / 5.0);
    out.channels["flow"] = 72.0 + 9.0 * std::sin(t / 11.0 + 1.2);
    out.rawChannels["t1"] = static_cast<int>(out.t1 * 10);
    out.rawChannels["t2"] = static_cast<int>(out.t2 * 10);

    // Synthesize a plausible PLC register image so the whole UI/CSV pipeline can
    // be exercised before the hardware and DM layout are confirmed.
    // Layout copied from Form1D.cs: words 0..9 = T1..T10 in 0.1 degC,
    // word 24 = limit bits, word 26 = output states.
    out.plcOk = true;
    out.plcEndCode = "0000";
    out.plcMessage = "simulated";
    out.plcWords.assign(50, 0);
    out.plcWords[0] = static_cast<unsigned int>(std::lround(out.t1 * 10.0));
    out.plcWords[1] = static_cast<unsigned int>(std::lround(out.t2 * 10.0));
    for (int i = 2; i < 10; ++i)
        out.plcWords[i] = static_cast<unsigned int>(std::lround((24.0 + 1.5 * std::sin(t / 8.0 + i)) * 10.0));
    out.plcWords[12] = 281;   // inlet water temperature
    out.plcWords[14] = 336;
    out.plcWords[16] = 274;
    out.plcWords[24] = 0x0007;  // limit bits all set
    out.plcWords[26] = 0x0003;  // OUT1 + OUT2 on
    out.statusOutRaw = out.plcWords[26];
    out.statusLimitRaw = out.plcWords[24];
    out.out1 = out.out2 = true;
    out.out3 = false;
    out.limit1 = out.limit2 = out.limit3 = true;
    out.plcTx = omron::BuildFinsReadFrame(plcCfg_.unit, blockStart_,
                                         static_cast<unsigned int>(out.plcWords.size()));
    {
        // 227-char response shape: '@' + 22 char header + 50 * 4 char words + FCS + '*' + CR
        std::string body = "@00FA000000000010000000";
        for (unsigned int w : out.plcWords) body += omron::FormatWord(w);
        out.plcRx = body + omron::ComputeFcs(body) + "*\r";
    }
    std::ostringstream regs;
    for (size_t i = 0; i < out.plcWords.size() && i < 8; ++i) {
        char buf[32];
        std::snprintf(buf, sizeof(buf), "D%04X=%04X", static_cast<unsigned>(0x10 + i), out.plcWords[i]);
        if (i) regs << ' ';
        regs << buf;
    }
    out.plcRegText = regs.str();
}

bool FuelDevice::Poll(DeviceSnapshot& out) {
    std::lock_guard<std::mutex> lk(mu_);
    out = DeviceSnapshot();
    out.ts = NowMs();

    if (simulate_) {
        SimulatePoll(out);
        return true;
    }

    std::map<std::string, std::vector<int>> moduleValues;
    std::ostringstream amErr;

    if (aiOpen_) {
        for (auto& m : analogModules_) {
            if (!m.enabled) continue;
            modbus::RtuResult r = (m.function == 4) ? aiBus_.ReadInput(m.slave, m.start, m.count)
                                                   : aiBus_.ReadHolding(m.slave, m.start, m.count);
            if (!r.ok) {
                amErr << m.name << "(" << r.message << ") ";
                continue;
            }
            const std::vector<unsigned int>& w = aiBus_.LastWords();
            std::vector<int> vals;
            vals.reserve(w.size());
            for (unsigned int v : w) vals.push_back(static_cast<int>(static_cast<short>(v & 0xFFFF)));
            m.lastValues = vals;
            moduleValues[m.name] = vals;
        }
    }

    for (const auto& ch : channels_) {
        if (!ch.enabled) continue;
        const double v = ChannelValue(ch, moduleValues);
        out.channels[ch.name] = v;
        auto it = moduleValues.find(ch.module);
        if (it != moduleValues.end() && ch.index >= 0 && ch.index < static_cast<int>(it->second.size()))
            out.rawChannels[ch.name] = it->second[ch.index];
    }
    out.t1 = out.channels.count("t1") ? out.channels["t1"] : 0.0;
    out.t2 = out.channels.count("t2") ? out.channels["t2"] : 0.0;

    // PLC polling: the first block drives the raw frame shown on the status page.
    bool plcReady = true;
    if (!simulate_) {
        std::string oe;
        plcReady = EnsurePlcOpen(oe);
        if (!plcReady) {
            out.plcOk = false;
            out.plcEndCode = "----";
            out.plcMessage = "PLC 串口 COM2 未打开（" + oe + "），本轮未读取";
            out.error = "plc: " + oe;
        }
    }
    std::ostringstream regs;
    bool first = true;
    if (plcReady) for (const auto& p : plcPolls_) {
        omron::HostLinkResult r = plc_.ReadDM(p.addr, p.count);
        if (first) {
            out.plcOk = r.ok;
            out.plcTx = r.tx;
            out.plcRx = r.rx;
            out.plcEndCode = r.endCode;
            out.plcMessage = r.message;
            out.plcWords = plc_.LastWords();
            first = false;
        }
        if (r.ok) {
            const auto& words = plc_.LastWords();
            for (size_t i = 0; i < words.size(); ++i) {
                char buf[40];
                std::snprintf(buf, sizeof(buf), "D%s=%04X",
                              omron::FormatAddress(p.addr + static_cast<unsigned>(i), plcCfg_.encoding).c_str(),
                              words[i]);
                if (regs.tellp() > 0) regs << ' ';
                regs << buf;
            }
        }
    }
    out.plcRegText = regs.str();

    // Map the polled DM block exactly like the original software does in Form1D.cs:
    // thermocouples are value * 0.1 degC, D0024 = limit bits, D0026 = output states.
    if (out.plcOk) {
        for (const auto& wc : plcWords_) {
            if (wc.index >= out.plcWords.size()) continue;
            const double v = static_cast<double>(out.plcWords[wc.index]) * wc.scale + wc.offset;
            out.channels[wc.name] = v;
            out.rawChannels[wc.name] = static_cast<int>(out.plcWords[wc.index]);
        }
        auto relIndex = [&](unsigned int absAddr) -> int {
            if (absAddr < blockStart_) return -1;
            const int i = static_cast<int>(absAddr - blockStart_);
            return (i >= 0 && i < static_cast<int>(out.plcWords.size())) ? i : -1;
        };
        const int oi = relIndex(statusOutAddr_);
        if (oi >= 0) {
            out.statusOutRaw = out.plcWords[oi];
            out.out1 = (out.statusOutRaw & 0x1u) != 0;
            out.out2 = (out.statusOutRaw & 0x2u) != 0;
            out.out3 = (out.statusOutRaw & 0x4u) != 0;
        }
        const int li = relIndex(statusLimitAddr_);
        if (li >= 0) {
            out.statusLimitRaw = out.plcWords[li];
            out.limit1 = (out.statusLimitRaw & 0x1u) != 0;
            out.limit2 = (out.statusLimitRaw & 0x2u) != 0;
            out.limit3 = (out.statusLimitRaw & 0x4u) != 0;
        }
        if (out.channels.count("t1")) out.t1 = out.channels["t1"];
        if (out.channels.count("t2")) out.t2 = out.channels["t2"];
    }
    if (!amErr.str().empty()) out.error = "analog: " + amErr.str();
    out.valid = out.plcOk || !moduleValues.empty();
    return out.valid;
}

PlcOpResult FuelDevice::WriteRegister(unsigned int addr, unsigned int value) {
    return WriteRegisters(addr, std::vector<unsigned int>{value});
}

PlcOpResult FuelDevice::WriteRegisters(unsigned int addr, const std::vector<unsigned int>& words) {
    std::lock_guard<std::mutex> lk(mu_);
    PlcOpResult out;
    if (!writeEnabled_) {
        out.message = "write disabled by config (write_enabled=false)";
        Logger::Instance().Warn("PLC write blocked: " + out.message);
        return out;
    }
    if (simulate_) {
        out.ok = true;
        out.tx = PreviewFrame(plcCfg_.unit, plcCfg_.encoding, addr, words);
        out.rx = "(simulated)";
        out.endCode = "0000";
        out.message = "simulated write accepted";
        Logger::Instance().Info("SIM write D" + omron::FormatAddress(addr, plcCfg_.encoding) + " <- " + out.tx);
        return out;
    }
    // A click must never disappear silently: if COM2 is not open the frame is not
    // built at all and the caller gets a sentence it can show the operator.
    std::string oe;
    if (!EnsurePlcOpen(oe)) {
        out.message = "PLC 串口 COM2 未打开（" + oe + "），指令未下发";
        out.endCode = "----";
        Logger::Instance().Error("PLC write skipped: " + out.message);
        return out;
    }
    omron::HostLinkResult r = plc_.WriteDM(addr, words);
    out.ok = r.ok;
    out.tx = r.tx;
    out.rx = r.rx;
    out.endCode = r.endCode;
    out.message = r.message;
    if (r.ok)
        Logger::Instance().Info("PLC write ok: D" + omron::FormatAddress(addr, plcCfg_.encoding) +
                                " words=" + std::to_string(words.size()));
    else
        Logger::Instance().Error("PLC write FAILED: " + r.message + " tx=" + util::frameToText(r.tx));
    return out;
}

PlcOpResult FuelDevice::ReadRegisters(unsigned int addr, unsigned int count) {
    std::lock_guard<std::mutex> lk(mu_);
    PlcOpResult out;
    if (simulate_) {
        out.ok = true;
        out.tx = omron::BuildFinsReadFrame(plcCfg_.unit, addr, count);
        out.endCode = "0000";
        out.message = "simulated read";
        out.words.assign(count, 0);
        return out;
    }
    omron::HostLinkResult r = plc_.ReadDM(addr, count);
    out.ok = r.ok;
    out.tx = r.tx;
    out.rx = r.rx;
    out.endCode = r.endCode;
    out.message = r.message;
    out.words = plc_.LastWords();
    return out;
}

std::string FuelDevice::PreviewFrame(int unit, omron::AddrEncoding enc,
                                    unsigned int addr, const std::vector<unsigned int>& words) {
    (void)enc;   // FA frames are always hex-addressed; kept for signature compatibility
    return omron::BuildFinsWriteFrame(unit, addr, words);
}

} // namespace device
