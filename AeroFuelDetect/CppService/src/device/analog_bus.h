#pragma once
// ============================================================================
// COM1 模拟量/仪表总线（RS485，Modbus RTU 主站）—— 独立模块
// ----------------------------------------------------------------------------
// 为什么单独一个 cpp：
//   这条 RS485 总线上的仪表（DTME08 / TC4118 / AI4117 / U23 / O61 / FIDAMAT）
//   和 COM2 的欧姆龙 PLC（Host Link / FINS 帧）完全是两套协议、两套参数、
//   两套失败模式。以前它们挤在 fuel_device.cpp 里，结果是：
//     · 改 COM1 的模块配置要动到 PLC 的轮询文件；
//     · COM1 打开失败会被报成"device open failed"，把 PLC 的真故障盖住；
//     · 通道换算代码和 PLC 的 DM 取字混在同一个函数里，谁也不敢改。
//   现在这里只做三件事：解析 analog 段 → 打开 COM1 → 按模块轮询并换算通道。
//   它不知道 PLC 存在，也不知道快照/状态存在（那归 fuel_device）。
//
// 关键约定：
//   - 一个 AnalogModule 就是"一个从站号 + 一块寄存器区"，模块之间可以同口不同站；
//   - 通道换算一律走两点标定 (raw_low..raw_high -> eng_low..eng_high)，
//     span=0 时才退回 divide（/100），并在日志里标明"未标定"；
//   - 任何一台模块失败只记该模块的错，不影响其它模块，也不让上层抛异常。
// ============================================================================
// COM1 RS485 bus: Modbus RTU master for the analog/instrument modules.
// Deliberately isolated from the PLC (COM2, Host Link) path.
#include <map>
#include <string>
#include <vector>
#include "platform/serial_port.h"
#include "protocol/modbus_rtu.h"
#include "util/json_min.h"

namespace device {

// 一台从站模块：从站号 + 功能码 + 起始寄存器 + 字数。
struct AnalogModuleConfig {
    std::string name;              // 显示用名字，同时是通道归属键
    int slave = 1;                 // Modbus 从站号（1..247）
    int function = 3;              // 3 = 读保持寄存器, 4 = 读输入寄存器
    unsigned int start = 0;        // 起始寄存器偏移（30001 这种编号要减 1）
    unsigned int count = 8;        // 一次读几个字
    bool enabled = false;          // 现场没接的模块保持 false，避免整条总线被拖死
    std::vector<int> lastValues;   // 上一轮原始值，供状态页/日志追溯
};

// 一个通道 = 某模块里的某个下标 + 两点标定 + 显示格式。
struct ChannelConfig {
    std::string name;              // "pressure" / "flow" / "t1" ...
    std::string module;            // 对应 AnalogModuleConfig::name
    int index = 0;                 // 模块寄存器块内的第几个字
    double rawLow = 0.0;           // 标定原始低点（例：4 mA = 4000）
    double engLow = 0.0;           // 对应的工程低点
    double rawHigh = 32767.0;      // 标定原始高点（例：20 mA = 20000）
    double engHigh = 100.0;        // 对应的工程高点（例：400 bar）
    std::string unit = "";         // 单位，仅显示用
    int decimals = 2;              // 显示小数位
    // "int16"（有符号）| "uint16"（无符号）| "float32"（连续两字，高字在前）
    std::string type = "int16";
    bool enabled = true;
};

// 解析一个串口段（plc / analog / serial）成 SerialConfig。
// 放在这里是为了让 COM1 和 COM2 用同一套字段名，不再各自复制一遍。
platform::SerialConfig ParseSerialSection(const jsonx::Value& v, const std::string& defaultPort);

class AnalogBus {
public:
    // 读 root["analog"]：port/baud/parity/timeout + modules[]；
    // channels[] 在 root 级（与 analog 平级），单独传进来。
    // 全部模块 enabled:false 时 Open() 不碰串口，直接记为"跳过"。
    bool LoadConfig(const jsonx::Value& analogSection, const jsonx::Value& channelsSection,
                    std::string& err);

    bool Open();
    void Close();
    bool IsOpen() const { return open_; }
    bool HasEnabledModule() const;

    // 轮询一轮：把每台 enabled 模块的原始值填进 moduleValues（键 = 模块名）。
    // 返回 true 表示至少一台模块读成功；err 里汇总失败模块及原因。
    bool ReadOnce(std::map<std::string, std::vector<int>>& moduleValues, std::string& err);

    // 把 moduleValues 换算成工程值 + 原始值两张表（供快照直接合并）。
    void ConvertAll(const std::map<std::string, std::vector<int>>& moduleValues,
                    std::map<std::string, double>& eng,
                    std::map<std::string, int>& raw) const;

    const std::vector<AnalogModuleConfig>& Modules() const { return modules_; }
    const std::vector<ChannelConfig>& Channels() const { return channels_; }

private:
    // 单通道换算：float32 走两字拼 IEEE754，其余走两点线性标定。
    double ChannelValue(const ChannelConfig& ch,
                        const std::map<std::string, std::vector<int>>& moduleValues) const;

    std::vector<AnalogModuleConfig> modules_;
    std::vector<ChannelConfig> channels_;
    platform::SerialConfig busCfg_;
    modbus::RtuMaster bus_;
    bool open_ = false;
};

} // namespace device
