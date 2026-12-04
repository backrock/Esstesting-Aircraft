#pragma once
// Ethernet I/O modules on Modbus TCP (the part the original .NET software never
// had, because the LabVIEW block did it separately).
//
//   PT100 module  : 8 input registers   raw/100      -> degC    (signed)
//   Analog module : 16 input registers  ch0 pressure, ch8 mass flow
//
// Registers and ranges come from the protocol sheet; every channel can be
// re-pointed or re-calibrated from service.json without a rebuild.
#include <atomic>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "platform/modbus_tcp.h"
#include "util/json_min.h"

#include "platform/modbus_mock.h"

namespace device {

struct MbChannelConfig {
    std::string name;             // engineering name, e.g. "pt1", "pressure", "flow"
    std::string alias;            // optional second key, e.g. "t_water_in"
    int index = 0;                // register offset inside the polled block
    bool isSigned = true;         // int16 when true, uint16 otherwise
    bool divideMode = false;      // true: value = raw / div      (PT100 style)
    double div = 100.0;
    double rawLow = 0.0;          // span mode: value = engLow + (raw-rawLow)*(engHigh-engLow)/(rawHigh-rawLow)
    double rawHigh = 20000.0;
    double engLow = 0.0;
    double engHigh = 100.0;
    std::string unit;
    int decimals = 2;
    // Has a real raw span (two-point calibration or a configured raw_low/raw_high).
    // divideMode-only channels keep their engineering value but are flagged
    // uncalibrated so limit alarms can be suppressed.
    bool calibrated = true;
};

struct MbDeviceConfig {
    std::string key;              // "pt100" / "analog" / "main"
    std::string name;             // display name
    std::string role;             // "pt100" | "analog" | other
    std::string ip = "192.168.1.11";
    int port = 502;
    int unit = 1;
    int function = 4;             // 04 = input registers, 03 = holding
    int start = 0;
    int count = 8;
    int connectTimeoutMs = 800;
    bool enabled = true;
    // 备用源：主源（从站 APP 汇总口，24 字）在线时不轮询它，主源掉线才接管。
    bool fallback = false;
    std::vector<MbChannelConfig> channels;
};

// Live state of one module (raw words + decoded values + health counters).
struct MbDeviceState {
    MbDeviceConfig cfg;
    mbnet::Client client;
    bool online = false;
    std::string error;
    std::vector<unsigned int> raw;
    long long updatedMs = 0;
    int okCount = 0;
    int errCount = 0;
    long long retryAfterMs = 0;   // 主源掉线后的退避时间，避免每拍都等一次连接超时
};

class ModbusHub {
public:
    ModbusHub() = default;
    ~ModbusHub();

    bool Init(const jsonx::Value& cfg, std::string& err);
    // Applied after Init: what the WPF 采集参数 page saved in config\acq_params.json
    // overrides the module address block and the pressure / flow / PT100 calibration,
    // so on-site calibration never needs a rebuild or a hand-edited service.json.
    void ApplyOverrides(const jsonx::Value& ov);
    // "aggregator" = 用从站 APP 汇总口（默认）；"direct" = 绕过 APP 直连 .11/.12。
    // 采集参数页的开关落到这个函数，改完重启程序生效。
    void SetSourceMode(const std::string& mode);
    void Start();                       // background thread every poll_ms
    void Stop();
    bool Running() const { return running_.load(); }

    void PollOnce();                    // one synchronous pass (thread body + --modbus-probe)
    int DeviceCount() const { return static_cast<int>(devices_.size()); }
    const std::vector<MbDeviceState>& Devices() const { return devices_; }
    bool Enabled() const { return enabled_; }
    bool MockMode() const { return mockMode_; }

    std::map<std::string, double> Values() const;         // last known engineering values
    bool Get(const std::string& name, double& out) const;
    bool AnyOnline() const;
    // True when the channel has a real span (two-point calibration or a configured
    // raw_low/raw_high). A divide-only channel (no span) is NOT calibrated and must
    // not drive limit alarms.
    bool IsCalibrated(const std::string& name) const;
    // Register word is an "input open / not wired" code (0x8000). The engineering
    // value stays visible for diagnosis but must not be trusted or alarmed on.
    bool IsInvalid(const std::string& name) const;
    std::string Json() const;                            // for the snapshot
    jsonx::Value JsonValue() const;

private:
    void Loop();
    void RefreshMockWords();
    void DropDevice(MbDeviceState& d);   // 断链：把该模块上一次的读数作废，防止旧值继续冒充在线数据
    static double Scale(const MbChannelConfig& ch, unsigned int raw);
    static unsigned int RawFromEng(const MbChannelConfig& ch, double eng);
    static std::string DeviceJson(const MbDeviceState& d);

    bool enabled_ = false;
    bool mockMode_ = false;              // no hardware: serve the loopback slave
    int mockPort_ = 15020;
    std::unique_ptr<mbnet::MockServer> mock_;
    int pollMs_ = 400;
    std::vector<MbDeviceState> devices_;
    std::atomic<bool> running_{false};
    std::thread thread_;
    mutable std::mutex mu_;
    std::map<std::string, double> values_;
    std::map<std::string, long long> valueTs_;
    std::set<std::string> invalid_;      // channel names whose last word was 0x8000
};

} // namespace device


