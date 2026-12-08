#include "fuel_device.h"
#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <sstream>
#include "util/logger.h"
#include "util/paths.h"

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
    // 设备自己的落盘位置随四目录布局写死，不在配置里重复写。
    logDir_ = util::EngineLogDir();
    dataDir_ = util::EngineDataDir();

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

    // PLC read block is fixed: DM0000..DM0049, one FA frame, 50 words.
    // No address, count or word-index config is kept here anymore.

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

    if (simulate_)
        Logger::SerialLog().Info("CONFIG: simulate=true -> no physical serial I/O will be performed");
    (void)err;
    return true;
}

bool FuelDevice::Open() {
    std::lock_guard<std::mutex> lk(mu_);
    if (simulate_) {
        Logger::SerialLog().Info("FuelDevice open (simulation backend)");
        return true;
    }
    std::string e;
    lastOpenAttemptMs_ = NowMs();
    if (!plc_.Open(plcCfg_, e)) {
        lastOpenError_ = e;
        Logger::SerialLog().Error("PLC open failed: " + e +
                                 " (the polling loop keeps retrying; check COM2 exists and is not held by the old program)");
        return false;
    }
    lastOpenError_.clear();
    plc_.SetTraceCallback([](const std::string& s) { Logger::SerialLog().Trace("[PLC] " + s); });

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
            Logger::SerialLog().Error("Analog bus open failed: " + e + " (PLC path keeps running)");
        } else {
            aiBus_.SetTraceCallback([](const std::string& s) { Logger::SerialLog().Trace("[AI] " + s); });
            aiOpen_ = true;
        }
    } else {
        aiOpen_ = false;
        Logger::SerialLog().Info("Analog bus skipped: every RS485 module is enabled:false");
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
        Logger::SerialLog().Warn("PLC reopen failed: " + e);
        return false;
    }
    lastOpenError_.clear();
    plc_.SetTraceCallback([](const std::string& s) { Logger::SerialLog().Trace("[PLC] " + s); });
    Logger::SerialLog().Info("PLC reopened ok (COM2) - link recovered without restarting the program");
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

void FuelDevice::SimulateApplyLimitWrite(unsigned int addr) {
    unsigned int target = simLimit_;
    std::string what;
    switch (addr) {
        case 0x0096: target = 2010; what = "温度到位（第3位=1）"; break;  // 旧工程 WEI1 = Mid(DT24,3,1)
        case 0x0097: target = 2100; what = "热流到位（第2位=1）"; break;  // 旧工程 WEI2 = Mid(DT24,2,1)
        case 0x0098: target = 1000; what = "样品到位（第1位=1）"; break;  // 旧工程 WEI3 = Mid(DT24,1,1)
        case 0x001F: target = 7;    what = "回原点，到位状态清零"; break;   // STOP_TEST
        default: return;
    }
    simLimitTarget_ = target;
    simLimitChangeMs_ = NowMs() + 1500;   // 模拟 PLC 执行机构的动作时间
    Logger::SerialLog().Info("SIM 定位写 D" + omron::FormatAddress(addr, plcCfg_.encoding) +
                           " -> 1.5s 后 DM0024 置 " + std::to_string(target) + "（" + what + "）");
}

void FuelDevice::SimulatePoll(DeviceSnapshot& out) {
    const double t = static_cast<double>(out.ts) / 1000.0;
    // 定位写指令的到位回执：到点后把状态字换成目标值，模拟 PLC 的到位点亮。
    if (simLimit_ != simLimitTarget_ && out.ts >= simLimitChangeMs_) {
        simLimit_ = simLimitTarget_;
        Logger::SerialLog().Info("SIM DM0024 -> " + std::to_string(simLimit_) + "（到位回执生效）");
    }
    out.valid = true;
    out.t1 = 25.0 + 2.2 * std::sin(t / 7.0);
    out.t2 = 24.3 + 1.6 * std::sin(t / 9.0 + 0.7);
    out.channels["t1"] = out.t1;
    out.channels["t2"] = out.t2;
    out.channels["pressure"] = 0.45 + 0.18 * std::sin(t / 5.0);
    out.channels["flow"] = 72.0 + 9.0 * std::sin(t / 11.0 + 1.2);
    out.rawChannels["t1"] = static_cast<int>(out.t1 * 10);
    out.rawChannels["t2"] = static_cast<int>(out.t2 * 10);

    // Synthesize a plausible PLC register image so the whole UI pipeline can
    // be exercised before the hardware and DM layout are confirmed.
    // Layout copied from Form1D.cs: words 0..9 = T1..T10 in 0.1 degC,
    // word 24 = limit bits, word 26 = output states.
    out.plcOk = true;
    out.plcEndCode = "0000";
    out.plcMessage = "simulated";
    out.plcWords[W_T1] = static_cast<unsigned int>(std::lround(out.t1 * 10.0));
    out.plcWords[W_T2] = static_cast<unsigned int>(std::lround(out.t2 * 10.0));
    for (int i = W_T3; i <= W_T10; ++i)
        out.plcWords[i] = static_cast<unsigned int>(std::lround((24.0 + 1.5 * std::sin(t / 8.0 + i)) * 10.0));
    out.plcWords[W_WATER_IN] = 2221;    // 22.21 ℃，与现场实测同量级
    out.plcWords[W_WATER_OUT] = 2212;   // 22.12 ℃
    out.plcWords[W_LIMIT_STATUS] = simLimit_;     // 7 = 未定位；2010/2100/1000 按旧工程取位各亮一灯
    out.plcWords[W_OUT_STATUS] = 2211;    // 十进制加权：个位1=风机通，十位1=点火通，百位2=循环油门断，千位2=zdxfczz 断
    out.statusOutRaw = out.plcWords[W_OUT_STATUS];
    out.statusLimitRaw = out.plcWords[W_LIMIT_STATUS];
    out.out1 = out.out2 = true;
    out.out3 = false;
    out.plcTx = omron::BuildFinsReadFrame(plcCfg_.unit, 0,
                                         static_cast<unsigned int>(W_COUNT));
    {
        // 227-char response shape: '@' + 22 char header + 50 * 4 char words + FCS + '*' + CR
        std::string body = "@00FA000000000010000000";
        for (unsigned int w : out.plcWords) body += omron::FormatWord(w);
        out.plcRx = body + omron::ComputeFcs(body) + "*\r";
    }
    std::ostringstream regs;
    for (size_t i = 0; i < W_COUNT && i < 8; ++i) {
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

    // PLC polling: one fixed block, DM0000..DM0049.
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
    if (plcReady) {
        omron::HostLinkResult r = plc_.ReadDM(0, static_cast<unsigned int>(W_COUNT));
        out.plcOk = r.ok;
        out.plcTx = r.tx;
        out.plcRx = r.rx;
        out.plcEndCode = r.endCode;
        out.plcMessage = r.message;
        const auto& src = plc_.LastWords();
        // 清零按整个数组的字节数，不是 50 字节。
        std::memset(out.plcWords, 0, sizeof(out.plcWords));
        // 整块原样拷贝 50 字，不按“已知/未知”筛选，也不解释未知偏移。
        const size_t n = std::min(src.size(), static_cast<size_t>(W_COUNT));
        if (n) std::memcpy(out.plcWords, src.data(), n * sizeof(unsigned int));
        if (r.ok) {
            std::ostringstream regs;
            for (size_t i = 0; i < W_COUNT; ++i) {
                char buf[40];
                std::snprintf(buf, sizeof(buf), "D%04X=%04X",
                              static_cast<unsigned>(i), out.plcWords[i]);
                if (i) regs << ' ';
                regs << buf;
            }
            out.plcRegText = regs.str();
        }
    }

    // Hard-coded word map. These are block offsets, not PLC addresses.
    // T1..T10: x0.1; water/liquid: x0.01 (same as the old Form1D labels).
    if (out.plcOk) {
        const auto& w = out.plcWords;

        out.channels["t1"] = w[W_T1] * 0.1;
        out.channels["t2"] = w[W_T2] * 0.1;
        out.channels["t3"] = w[W_T3] * 0.1;
        out.channels["t4"] = w[W_T4] * 0.1;
        out.channels["t5"] = w[W_T5] * 0.1;
        out.channels["t6"] = w[W_T6] * 0.1;
        out.channels["t7"] = w[W_T7] * 0.1;
        out.channels["t8"] = w[W_T8] * 0.1;
        out.channels["t9"] = w[W_T9] * 0.1;
        out.channels["t10"] = w[W_T10] * 0.1;

        out.rawChannels["t1"] = static_cast<int>(w[W_T1]);
        out.rawChannels["t2"] = static_cast<int>(w[W_T2]);
        out.rawChannels["t3"] = static_cast<int>(w[W_T3]);
        out.rawChannels["t4"] = static_cast<int>(w[W_T4]);
        out.rawChannels["t5"] = static_cast<int>(w[W_T5]);
        out.rawChannels["t6"] = static_cast<int>(w[W_T6]);
        out.rawChannels["t7"] = static_cast<int>(w[W_T7]);
        out.rawChannels["t8"] = static_cast<int>(w[W_T8]);
        out.rawChannels["t9"] = static_cast<int>(w[W_T9]);
        out.rawChannels["t10"] = static_cast<int>(w[W_T10]);

        // 进水 / 出水温度：照旧工程 Form1D 的 LabelDT12 / LabelDT14，x0.01 ℃。
        // 现场实测 DM12=2221 -> 22.21 ℃、DM14=2212 -> 22.12 ℃。
        out.channels["t_water_in"] = w[W_WATER_IN] * 0.01;
        out.channels["t_water_out"] = w[W_WATER_OUT] * 0.01;

        out.statusOutRaw = w[W_OUT_STATUS];
        out.statusLimitRaw = w[W_LIMIT_STATUS];
        // 001A 是十进制加权字，四路各占一位，1=通 / 2=断：个位 101.04 风机、
        // 十位 101.05 点火、百位 101.06 循环油门、千位 101.07 zdxfczz。
        // 必须按十进制取位，不能按二进制位掩码（2222 是四路全断，不是 bit1）。
        out.out1 = (out.statusOutRaw / 1u) % 10u == 1u;
        out.out2 = (out.statusOutRaw / 10u) % 10u == 1u;
        out.out3 = (out.statusOutRaw / 100u) % 10u == 1u;
        // 到位判据只保留一份实现：business\detect_flow.cpp 的 LimitDigitIsOne()
        // 直接吃 statusLimitRaw，这里不再重复取位，免得改一处漏一处。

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
        Logger::SerialLog().Warn("PLC write blocked: " + out.message);
        return out;
    }
    // 协议边界先于任何串口/模拟动作：地址、字数、字值不合规时连帧都不组。
    std::string bad;
    if (!omron::ValidateDmWrite(addr, words, bad)) {
        out.message = bad;
        Logger::SerialLog().Warn("PLC write blocked: " + bad);
        return out;
    }
    if (simulate_) {
        out.ok = true;
        out.tx = PreviewFrame(plcCfg_.unit, plcCfg_.encoding, addr, words);
        out.rx = "(simulated)";
        out.endCode = "0000";
        out.message = "simulated write accepted";
        Logger::SerialLog().Info("SIM write D" + omron::FormatAddress(addr, plcCfg_.encoding) + " <- " + out.tx);
        SimulateApplyLimitWrite(addr);
        return out;
    }
    // A click must never disappear silently: if COM2 is not open the frame is not
    // built at all and the caller gets a sentence it can show the operator.
    std::string oe;
    if (!EnsurePlcOpen(oe)) {
        out.message = "PLC 串口 COM2 未打开（" + oe + "），指令未下发";
        out.endCode = "----";
        Logger::SerialLog().Error("PLC write skipped: " + out.message);
        return out;
    }
    omron::HostLinkResult r = plc_.WriteDM(addr, words);
    out.ok = r.ok;
    out.tx = r.tx;
    out.rx = r.rx;
    out.endCode = r.endCode;
    out.message = r.message;
    if (r.ok)
        Logger::SerialLog().Info("PLC write ok: D" + omron::FormatAddress(addr, plcCfg_.encoding) +
                                " words=" + std::to_string(words.size()));
    else
        Logger::SerialLog().Error("PLC write FAILED: " + r.message + " tx=" + util::frameToText(r.tx));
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
