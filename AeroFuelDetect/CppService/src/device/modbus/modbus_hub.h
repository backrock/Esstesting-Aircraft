#pragma once
// ============================================================================
// 以太网 I/O 模块采集调度（Modbus TCP）——旧 .NET 程序没有这一块，
// 当年是 LabVIEW 单独去读的，现在由本工程接管，供曲线与状态页使用。
// ----------------------------------------------------------------------------
// 两类模块：
//   PT100 模块 ：8 个输入寄存器，原始值 / 100 = ℃（有符号）
//   模拟量模块：16 个输入寄存器，ch0 = 压力，ch8 = 质量流量
//
// 数据源（2026-12-17 起自动切换，无开关）：
//   从站 APP 汇总口优先：127.0.0.1:502（从站 APP 把算好的 24 个工程量一次给出来，÷100）
//   主站模块备用      ：192.168.1.11（模拟量 16 字，原始 4~20 mA 码，按厂家公式两点法换算）、
//                       192.168.1.12（PT100 8 字，÷100 有符号）
// 从站在线时不轮询主站模块；从站掉线，主站模块自动接手；从站恢复后主站模块让位。
//
// 数据可靠性约定（现场验收要求）：
//   - 模块断链时把上一次读数作废（DropDevice），不允许旧值继续冒充在线；
//   - 原始字 0x8000 视为"输入开路/未接线"，值仍显示但不参与平均值与报告；
//   - 只有带真实量程（两点标定或配置了 raw_low/raw_high）的通道才算已标定，
//     仅做除法换算的通道标记为未标定。
//
// 寄存器地址、量程、数据源开关全部来自 Modbus\config\modbus.json（唯一来源）。
// 界面「采集参数」页写的就是这份文件，改完重启程序生效，不需要重新编译。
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

#include "modbus_types.h"    // MbChannelConfig / MbDeviceConfig / MbDeviceState（纯数据）
#include "../device_module.h"
#include "util/json_min.h"

namespace modbus {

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
    // 配置唯一来源：Modbus\config\modbus.json（Init 一次读完）。引擎不再接受界面侧的
    // 覆盖文件——界面要改地址/标定就直接改这份 json，改完重启程序生效。
    // 数据源不再有开关：主站模块(.11/.12)优先，APP 汇总口(127.0.0.1:502)自动备用。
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


