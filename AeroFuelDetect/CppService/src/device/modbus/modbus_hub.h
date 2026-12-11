#pragma once
// ============================================================================
// 以太网 I/O 模块采集调度（Modbus TCP）——旧 .NET 程序没有这一块，
// 当年是 LabVIEW 单独去读的，现在由本工程接管，供曲线与状态页使用。
// ----------------------------------------------------------------------------
// 两类模块：
//   PT100 模块 ：8 个输入寄存器，原始值 / 100 = ℃（有符号）
//   模拟量模块：16 个输入寄存器，ch0 = 压力，ch8 = 质量流量
//
// 两条取数路径（SetSourceMode 切换，改完重启生效）：
//   aggregator（默认）：读从站 APP 的汇总口（一次 24 字把两块模块的通道拼在一起）
//   direct            ：绕过 APP，直连 192.168.1.11 / .12 两块模块
// 汇总口在线时不会去轮询直连模块；汇总口掉线才由直连模块接管（fallback 标记）。
//
// 数据可靠性约定（现场验收要求）：
//   - 模块断链时把上一次读数作废（DropDevice），不允许旧值继续冒充在线；
//   - 原始字 0x8000 视为"输入开路/未接线"，值仍显示但不参与平均值与报告；
//   - 只有带真实量程（两点标定或配置了 raw_low/raw_high）的通道才算已标定，
//     仅做除法换算的通道标记为未标定。
//
// 寄存器地址与量程全部来自 service.json 的 modbus 段，
// 现场标定结果从 config\acq_params.json 覆盖（ApplyOverrides），不需要重新编译。
// ============================================================================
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
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "modbus_tcp.h"
#include "../device_module.h"
#include "util/json_min.h"

namespace modbus {

struct MbChannelConfig {
    std::string name;             // 工程名，如 "pt1" / "pressure" / "flow"，曲线上按这个名字取数
    std::string alias;            // 第二别名（如 "t_water_in"），老配置兼容用
    int index = 0;                // 在本次轮询块内的寄存器偏移（不是绝对地址）
    bool isSigned = true;         // true 按 int16 解析，false 按 uint16
    bool divideMode = false;      // true：值 = raw / div（PT100 这种千分位整数用）
    double div = 100.0;
    double rawLow = 0.0;          // 量程模式：值 = engLow + (raw-rawLow)*(engHigh-engLow)/(rawHigh-rawLow)
    double rawHigh = 20000.0;
    double engLow = 0.0;
    double engHigh = 100.0;
    std::string unit;             // 显示单位（℃ / kPa / g/s）
    int decimals = 2;             // 显示小数位
    // 是否有真实量程（两点标定，或配置了 raw_low/raw_high）。
    // 只做除法换算的通道仍显示工程值，但标记为未标定，报告里不能被当成已标定数据。
    bool calibrated = true;
};

struct MbDeviceConfig {
    std::string key;              // 配置键："pt100" / "analog" / "main"（main = 汇总口）
    std::string name;             // 界面显示名
    std::string role;             // "pt100" | "analog" | 其它
    std::string ip = "192.168.1.11";
    int port = 502;
    int unit = 1;                 // 从站单元号，两块模块都是 1
    int function = 4;             // 04 = 输入寄存器（实测值都在这里），03 = 保持寄存器
    int start = 0;                // 起始寄存器地址（10 进制）
    int count = 8;                // 本次读取字数
    int connectTimeoutMs = 800;
    bool enabled = true;
    // 备用源：主源（从站 APP 汇总口，24 字）在线时不轮询它，主源掉线才接管。
    bool fallback = false;
    std::vector<MbChannelConfig> channels;   // 本次读到的字怎么分给各通道
};

// 单个模块的运行态：配置 + 连接 + 最近一次原始字 + 工程值 + 健康计数。
struct MbDeviceState {
    MbDeviceConfig cfg;
    modbus::Client client;
    bool online = false;
    std::string error;
    std::vector<unsigned int> raw;
    long long updatedMs = 0;
    int okCount = 0;
    int errCount = 0;
    long long retryAfterMs = 0;   // 主源掉线后的退避时间，避免每拍都等一次连接超时
};

// 采集调度器：后台线程按 poll_ms（默认 400ms，与老 LabVIEW 一致）轮询各模块，
// 结果汇总成 values_（通道名 -> 工程值），供 CoreBridge 打包进 snapshot。
// 线程安全：values_ 与 invalid_ 由 mu_ 保护，Values()/Get() 可随时调用。
class ModbusHub : public module::DeviceModule {
public:
    ModbusHub() = default;
    ~ModbusHub();

    // module::DeviceModule（Engine 按注册表遍历；本模块不声明动作，只采集）
    const char* Name() const override { return "modbus"; }
    bool LoadConfig(const jsonx::Value& cfg, std::string& err) override {
        return Init(cfg.get("modbus_tcp"), err);   // 只读自己那一段
    }
    bool Open() override { return true; }                       // TCP 连接由采集线程负责重连
    bool Start(std::string& err) override { Start(); err.clear(); return true; }
    std::string Info() const override;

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
    bool Simulate() const { return simulate_; }   // 仿真：只给值，不发帧
    int DeviceCount() const { return static_cast<int>(devices_.size()); }
    const std::vector<MbDeviceState>& Devices() const { return devices_; }
    bool Enabled() const { return enabled_; }

    std::map<std::string, double> Values() const;         // last known engineering values
    bool Get(const std::string& name, double& out) const;
    bool AnyOnline() const;
    // True when the channel has a real span (two-point calibration or a configured
    // raw_low/raw_high). A divide-only channel (no span) is NOT calibrated.
    bool IsCalibrated(const std::string& name) const;
    // Register word is an "input open / not wired" code (0x8000). The engineering
    // value stays visible for diagnosis but must not be trusted.
    bool IsInvalid(const std::string& name) const;
    std::string Json() const;                            // for the snapshot
    jsonx::Value JsonValue() const;

private:
    void Loop();
    // 仿真：不组 MBAP、不开 socket，按时间直接生成压力/流量/温度三路工程值。
    void SimulatePoll();
    // 断链：把该模块上一次的读数作废，防止旧值继续冒充在线数据。
    // 现场表现过"模块没接但曲线还在动"，根因就是没作废旧值。
    void DropDevice(MbDeviceState& d);
    // 原始字 -> 工程值：优先量程模式（两点标定），否则除法模式；带符号位判断。
    static double Scale(const MbChannelConfig& ch, unsigned int raw);
    // 工程值 -> 原始字：两点标定反算（下发设定值/模拟校验用）。
    static unsigned int RawFromEng(const MbChannelConfig& ch, double eng);
    static std::string DeviceJson(const MbDeviceState& d);

    bool enabled_ = false;
    bool simulate_ = false;                 // true => 只给物理值，不发任何报文
    long long simStartMs_ = 0;              // 仿真起点，用于算曲线相位
    int pollMs_ = 400;                      // 轮询周期，与老 LabVIEW 的 ~400ms 对齐
    std::vector<MbDeviceState> devices_;
    std::atomic<bool> running_{false};
    std::thread thread_;
    mutable std::mutex mu_;
    std::map<std::string, double> values_;  // 通道名 -> 最近工程值
    std::map<std::string, long long> valueTs_; // 通道名 -> 最近更新时间（判断是否新鲜）
    std::set<std::string> invalid_;         // 原始字为 0x8000（开路/未接线）的通道名
};

} // namespace modbus


