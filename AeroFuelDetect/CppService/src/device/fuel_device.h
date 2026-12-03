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

struct PlcPollConfig {
    std::string name;
    std::string cmd = "RD";
    unsigned int addr = 0;
    unsigned int count = 10;
};

// Maps one word of the polled DM block to a named engineering value.
// The original bench reads DM0000..DM0049 in one 50-word FA frame and scales
// thermocouples as value * 0.1 degC (Form1D.cs Timer1_Tick).
struct PlcWordConfig {
    std::string name;              // "t1" .. "t10", "t_water_in", ...
    unsigned int index = 0;        // word index inside the polled block (0-based)
    double scale = 1.0;
    double offset = 0.0;
    std::string unit = "";
    int decimals = 1;
};

struct AlarmConfig {
    bool enabled = true;
    double pressureMax = 1e9;
    double pressureMin = -1e9;
    double temperatureMax = 1e9;
    double flowMax = 1e9;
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
    std::vector<unsigned int> plcWords;

    // Status words read back from the PLC (Form1D.cs reads them from the same block):
    //   D0024 -> 3 limit/position bits (LabelWEI1..3)
    //   D0026 -> 3 output states, bit0=D0014, bit1=D0015, bit2=D0016 (Button4..6 colors)
    unsigned int statusOutRaw = 0;
    unsigned int statusLimitRaw = 0;
    bool out1 = false, out2 = false, out3 = false;
    bool limit1 = false, limit2 = false, limit3 = false;

    // 以太网模块（192.168.1.11/.12）的工程值：另一条链路，只给报告 CSV 的
    // "流体压力 kPa / 流体温度 ℃ / 流体流量" 三列用；没取到就是 NaN。
    // 台账口径见 config report.*_channel。
    bool modbusOk = false;
    double modbusPressureBar = std::nan("");
    double modbusTempC = std::nan("");
    double modbusFlowLpm = std::nan("");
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
    const std::vector<PlcPollConfig>& PlcPolls() const { return plcPolls_; }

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
    std::vector<PlcPollConfig> plcPolls_;
    std::vector<PlcWordConfig> plcWords_;
    unsigned int blockStart_ = 0;          // DM address of plcPolls_[0]
    unsigned int statusOutAddr_ = 0x0026;  // absolute DM address of the output-state word
    unsigned int statusLimitAddr_ = 0x0024;
    AlarmConfig alarm_;

    modbus::RtuMaster aiBus_;
    bool aiOpen_ = false;
    long long lastOpenAttemptMs_ = 0;
    std::string lastOpenError_;
    std::mutex mu_;
};

// Milliseconds since epoch.
long long NowMs();

} // namespace device

