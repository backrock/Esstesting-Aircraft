#pragma once
// ============================================================================
// Modbus 模块配置与运行态（纯数据，不放调度逻辑）
// ----------------------------------------------------------------------------
// 为什么单独一个头：ModbusHub 是这三台以太网模块对外的唯一门面，
// 但它的配置结构（通道/量程/主备）也被诊断工具直接读。
// 把数据提到这里，hub 头只 include 本文件，不上层的编译单元各自决定要不要看细节。
//
// 数据来源唯一：Modbus\config\modbus.json。这里只定义"读进来之后长什么样"。
// ============================================================================
#include <string>
#include <vector>

#include "modbus_tcp.h"     // modbus::Client（每个模块一条 TCP 连接）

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

} // namespace modbus
