// =============================================================================
// COM1 模拟量总线实现（Modbus RTU 主站）
//
// 一轮 ReadOnce 的动作：
//   1) 逐台 enabled 模块发一帧读（fc03 保持寄存器 / fc04 输入寄存器）
//   2) 每台模块的应答按"有符号 short"存进 lastValues，并汇总到 moduleValues
//   3) 失败只记在 err 里（"模块名(原因)"），继续下一台——一条总线上一台掉线
//      不能让其余仪表也读不到
// ConvertAll 再把原始值按通道的两点标定换算成工程值。
//
// 注意：这里不发任何写帧，RS485 侧只读。
// =============================================================================
#include "analog_bus.h"
#include <cctype>
#include <cmath>
#include <cstring>
#include <vector>
#include "util/logger.h"

namespace device {

using util::Logger;

platform::SerialConfig ParseSerialSection(const jsonx::Value& v, const std::string& defaultPort) {
    platform::SerialConfig sc;
    sc.port = v.has("port") ? v.get("port").asString() : defaultPort;
    sc.baud = static_cast<int>(v.get("baud").asInt(9600));
    sc.dataBits = static_cast<int>(v.get("data_bits").asInt(7));
    const std::string parity = v.get("parity").asString("E");
    sc.parity = parity.empty() ? 'E'
                               : static_cast<char>(std::toupper(static_cast<unsigned char>(parity[0])));
    sc.stopBits = static_cast<int>(v.get("stop_bits").asInt(2));
    sc.readTimeoutMs = static_cast<int>(v.get("timeout_ms").asInt(600));
    sc.writeTimeoutMs = static_cast<int>(v.get("write_timeout_ms").asInt(500));
    return sc;
}

bool AnalogBus::LoadConfig(const jsonx::Value& analogSection, const jsonx::Value& channelsSection,
                           std::string& err) {
    (void)err;
    modules_.clear();
    channels_.clear();
    busCfg_ = ParseSerialSection(analogSection, "COM1");

    const jsonx::Value& mods = analogSection.get("modules");
    for (size_t i = 0; i < mods.size(); ++i) {
        const jsonx::Value& m = mods.at(i);
        AnalogModuleConfig mc;
        mc.name = m.get("name").asString("AI" + std::to_string(i));
        mc.slave = static_cast<int>(m.get("slave").asInt(1));
        mc.function = static_cast<int>(m.get("function").asInt(3));
        mc.start = static_cast<unsigned int>(m.get("start").asInt(0));
        mc.count = static_cast<unsigned int>(m.get("count").asInt(8));
        mc.enabled = m.get("enabled").asBool(true);
        modules_.push_back(mc);
    }

    // 通道表在 root["channels"]（与 analog 段平级）。
    const jsonx::Value& chs = channelsSection;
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
    return true;
}

bool AnalogBus::HasEnabledModule() const {
    for (const auto& m : modules_) {
        if (m.enabled) return true;
    }
    return false;
}

bool AnalogBus::Open() {
    // 全部模块都关着就别打开串口：以前这里会去开 COM1，开失败把"设备没起来"
    // 的锅甩到 COM1 上，现场看不出真正是 COM2 的问题。
    if (!HasEnabledModule()) {
        open_ = false;
        Logger::SerialLog().Info("Analog bus skipped: every RS485 module is enabled:false");
        return false;
    }
    modbus::RtuConfig rc;
    rc.serial = busCfg_;
    rc.responseTimeoutMs = busCfg_.readTimeoutMs;
    std::string e;
    if (!bus_.Open(rc, e)) {
        open_ = false;
        Logger::SerialLog().Error("Analog bus (COM1) open failed: " + e +
                                  "  —— PLC(COM2) 那条路不受影响，继续跑");
        return false;
    }
    bus_.SetTraceCallback([](const std::string& s) { Logger::SerialLog().Trace("[AI] " + s); });
    open_ = true;
    return true;
}

void AnalogBus::Close() {
    bus_.Close();
    open_ = false;
}

bool AnalogBus::ReadOnce(std::map<std::string, std::vector<int>>& moduleValues, std::string& err) {
    err.clear();
    if (!open_) {
        err = "COM1 未打开";
        return false;
    }
    bool anyOk = false;
    for (auto& m : modules_) {
        if (!m.enabled) continue;
        modbus::RtuResult r = (m.function == 4) ? bus_.ReadInput(m.slave, m.start, m.count)
                                                : bus_.ReadHolding(m.slave, m.start, m.count);
        if (!r.ok) {
            err += m.name + "(" + r.message + ") ";
            continue;
        }
        const std::vector<unsigned int>& w = bus_.LastWords();
        std::vector<int> vals;
        vals.reserve(w.size());
        // 统一按有符号 short 解释：多数 AI 模块 16 位 AD、断偶给 0x8000。
        for (unsigned int v : w) vals.push_back(static_cast<int>(static_cast<short>(v & 0xFFFFu)));
        m.lastValues = vals;
        moduleValues[m.name] = vals;
        anyOk = true;
    }
    return anyOk;
}

double AnalogBus::ChannelValue(const ChannelConfig& ch,
                               const std::map<std::string, std::vector<int>>& moduleValues) const {
    auto it = moduleValues.find(ch.module);
    if (it == moduleValues.end()) return 0.0;
    if (ch.index < 0 || ch.index >= static_cast<int>(it->second.size())) return 0.0;

    if (ch.type == "float32") {
        // 两字拼 IEEE754，高字在前（西门子 U23/O61 通信模块的排法）。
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
    if (ch.type == "uint16") raw = static_cast<double>(word & 0xFFFF);
    else raw = static_cast<double>(static_cast<short>(word & 0xFFFF));

    // 两点线性标定：(raw - rawLow) / (rawHigh - rawLow) * (engHigh - engLow) + engLow。
    // span = 0 说明配置没填量程，只能退回"除以 100"，这条分支出来的数一律按未标定看待。
    const double span = ch.rawHigh - ch.rawLow;
    if (std::fabs(span) < 1e-12) return ch.engLow;
    const double t = (raw - ch.rawLow) / span;
    return ch.engLow + t * (ch.engHigh - ch.engLow);
}

void AnalogBus::ConvertAll(const std::map<std::string, std::vector<int>>& moduleValues,
                           std::map<std::string, double>& eng,
                           std::map<std::string, int>& raw) const {
    for (const auto& ch : channels_) {
        if (!ch.enabled) continue;
        eng[ch.name] = ChannelValue(ch, moduleValues);
        auto it = moduleValues.find(ch.module);
        if (it != moduleValues.end() && ch.index >= 0 && ch.index < static_cast<int>(it->second.size()))
            raw[ch.name] = it->second[ch.index];
    }
}

} // namespace device
