#pragma once
// Device layer: Omron CP1H (Host Link, COM2) + ADAM analog input modules (Modbus RTU, COM1).
// Any number of analog modules can share one serial port; channels are mapped to
// engineering values through an explicit two-point calibration in service.json.
#include <cmath>
#include <string>
#include <vector>
#include <map>
#include <mutex>
#include "protocol/hostlink.h"
#include "protocol/modbus_rtu.h"
#include "util/json_min.h"

namespace device {

struct AnalogModuleConfig {
    std::string name;
    int slave = 1;
    int function = 3;              // 3 = read holding, 4 = read input
    unsigned int start = 0;
    unsigned int count = 8;
    bool enabled = true;
    std::vector<int> lastValues;   // last raw register values (for trace)
};

struct ChannelConfig {
    std::string name;              // "t1", "pressure", ...
    std::string module;            // analog module name
    int index = 0;                 // channel index inside the module block
    double rawLow = 0.0;
    double engLow = 0.0;
    double rawHigh = 32767.0;
    double engHigh = 100.0;
    std::string unit = "";
    int decimals = 2;
    // "int16" | "uint16" | "float32". float32 = two consecutive registers with
    // the high word first (Siemens U23/O61 COM-module format, big endian).
    std::string type = "int16";
    bool enabled = true;
};

// One FA frame reads DM0000..DM0049 (50 words, 227-char response), exactly the
// constant in AForm4.cs. The enum is the block offset, not the PLC address:
//   W_LIMIT_STATUS = 24 means plcWords[24], i.e. the 25th word in this block.
// Do not turn it into 0x24 / D0024 address arithmetic.
enum PlcWordIndex : unsigned int {
    W_T1 = 0,              // 旧 LabelT1，x0.1 ℃
    W_T2 = 1,              // 旧 LabelT2，x0.1 ℃
    W_T3 = 2,              // 旧 LabelT3，x0.1 ℃
    W_T4 = 3,              // 旧 LabelT4，x0.1 ℃
    W_T5 = 4,              // 旧 LabelT5，x0.1 ℃
    W_T6 = 5,              // 旧 LabelT6，x0.1 ℃
    W_T7 = 6,              // 旧 LabelT7，x0.1 ℃
    W_T8 = 7,              // 旧 LabelT8，原工程按 x0.00001，现场以实测标定为准
    W_T9 = 8,              // 旧 LabelT9，x0.1 ℃
    W_T10 = 9,             // 旧 LabelT10 / TextBox8，x0.1，报告里作液体流量

    // 进水 / 出水温度：偏移 12 / 14（D000C / D000E），旧工程 LabelDT12 / LabelDT14，x0.01 ℃。
    // 现场实测 DM12=2221 -> 22.21 ℃、DM14=2212 -> 22.12 ℃（现场联调记录）。照旧工程取这两路。
    W_WATER_IN = 12,
    W_WATER_OUT = 14,
    // 偏移 16（D0010）旧工程按液温显示，现场未核对温度计，暂不映射。
    W_RS1 = 17,            // 旧 LabelRS1，热流/冷却水相关原始值
    W_TA2 = 19,             // 旧 LabelTA2，温度校准页原始值

    W_LIMIT_STATUS = 24,   // 旧 strIncoming2B[24]，到位状态；不是 PLC 地址 D0024
    W_OUT_STATUS = 26,     // 旧 strIncoming2B[26]，供气/点火/喷油状态；不是 PLC 地址 D0026

    // 其余偏移旧工程没有解释，但整块 50 字原样保存，读到什么就是什么。
    W_COUNT = 50
};

struct PlcOpResult {
    bool ok = false;
    std::string tx;
    std::string rx;
    std::string endCode;
    std::string message;
    std::vector<unsigned int> words;
};

struct DeviceSnapshot {
    long long ts = 0;
    bool valid = false;
    std::string error;

    double t1 = 0.0;
    double t2 = 0.0;
    std::map<std::string, double> channels;   // engineering values by channel name
    std::map<std::string, int> rawChannels;   // raw register values for traceability

    bool plcOk = false;
    std::string plcTx;
    std::string plcRx;
    std::string plcEndCode;
    std::string plcMessage;
    std::string plcRegText;                   // "D006E=0100 D006F=0200 ..."
    unsigned int plcWords[W_COUNT]{};

    // 状态字直接取同一个 50 字块里的固定下标：
    //   W_LIMIT_STATUS -> 到位状态
    //   W_OUT_STATUS   -> 供气/点火/喷油输出状态
    unsigned int statusOutRaw = 0;
    unsigned int statusLimitRaw = 0;
    bool out1 = false, out2 = false, out3 = false;
};

class FuelDevice {
public:
    bool LoadConfig(const jsonx::Value& root, std::string& err);
    bool Open();
    void Close();
    bool IsOpen() const;

    bool Poll(DeviceSnapshot& out);

    PlcOpResult WriteRegister(unsigned int addr, unsigned int value);
    PlcOpResult WriteRegisters(unsigned int addr, const std::vector<unsigned int>& words);
    PlcOpResult ReadRegisters(unsigned int addr, unsigned int count);

    bool Simulate() const { return simulate_; }
    bool WriteEnabled() const { return writeEnabled_; }
    const jsonx::Value& RawConfig() const { return raw_; }
    const std::string& PlcAddressEncoding() const { return addrEncodingText_; }

    // Diagnostics: opens nothing, prints the frame that would be sent for a write.
    static std::string PreviewFrame(int unit, omron::AddrEncoding enc,
                                    unsigned int addr, const std::vector<unsigned int>& words);

private:
    void SimulatePoll(DeviceSnapshot& out);
    double ChannelValue(const ChannelConfig& ch, const std::map<std::string, std::vector<int>>& moduleValues) const;
    // Reopens COM2 when it is not open (rate limited). Every write and every poll
    // goes through this, so unplugging / closing the old bench software recovers
    // instead of leaving the process dead until a restart.
    bool EnsurePlcOpen(std::string& err);

    jsonx::Value raw_;
    bool simulate_ = true;
    bool writeEnabled_ = true;
    int sampleIntervalMs_ = 500;
    std::string logDir_ = "logs";
    std::string dataDir_ = "data";

    omron::HostLinkConfig plcCfg_;
    omron::HostLink plc_;
    std::string addrEncodingText_ = "hex";

    std::vector<AnalogModuleConfig> analogModules_;
    platform::SerialConfig analogBusCfg_;
    std::vector<ChannelConfig> channels_;

    modbus::RtuMaster aiBus_;
    bool aiOpen_ = false;
    long long lastOpenAttemptMs_ = 0;
    std::string lastOpenError_;

    // ---- 仅仿真用：模拟 PLC 对定位/回原点的到位回执 ----
    // 现场 PLC 收到 D0096/D0097/D0098 后自己会把 DM0024 的对应位写成 1。
    // 仿真端没有 PLC，就在写指令后延迟 1.5 s 把状态字改成对应的 4 位十进制值，
    // 让"等到位"这一步和到位按钮都能在模拟环境里跑通。
    unsigned int simLimit_ = 7;            // 当前 DM0024 值（十进制，旧工程按 4 位串取位）
    unsigned int simLimitTarget_ = 7;      // 目标值
    long long simLimitChangeMs_ = 0;       // 目标值的生效时刻
    void SimulateApplyLimitWrite(unsigned int addr);

    std::mutex mu_;
};

// Milliseconds since epoch.
long long NowMs();

} // namespace device

