#pragma once
// ============================================================================
// Modbus RTU 主站（RS485/RS232 上跑）
// ----------------------------------------------------------------------------
// 支持的四个功能码：
//   0x03 读保持寄存器、0x04 读输入寄存器、0x06 写单个寄存器、0x10 写多个寄存器。
// 使用对象：ADAM-4000/5000（Modbus 模式）、台达 DT3 温控表、U23 采集模块等
// 现场总线上挂的仪表。与 PLC 的 Host Link 完全分开（两套协议、两条串口），
// 严禁在同一串口上混用（见 modbus_hub.cpp 的注释）。
//
// 帧结构（标准 RTU）：从站号(1) + 功能码(1) + 数据(N) + CRC16(2, 低字节在前)。
// 应答校验：CRC 正确 + 功能码一致；若功能码 = 原码 | 0x80 则为异常应答，
// 异常码在 exception 字段里（1=非法功能、2=非法地址、3=非法数据、4=从站故障）。
// ============================================================================
// Modbus RTU master: 0x03 read holding, 0x04 read input, 0x06 write single register,
// 0x10 write multiple registers. Used for ADAM-4000/5000 (Modbus mode) and Delta DT3.
#include <string>
#include <vector>
#include <mutex>
#include <functional>
#include "platform/serial_port.h"

namespace modbus {

struct RtuConfig {
    platform::SerialConfig serial;   // COM 口 + 波特率 + 校验（RS485 场景注意 8N1/8E1 与仪表一致）
    int responseTimeoutMs = 500;     // 单帧应答超时；RS485 总线建议不少于 500ms
    int retries = 2;                 // 失败后额外重发次数（读幂等；写会重复写同值，也安全）
};

// 一次 RTU 事务的结果。exception>0 表示仪表明确回了异常码，不是没应答。
struct RtuResult {
    bool ok = false;      // 是否成功（CRC 对、功能码对、非异常应答）
    bool timedOut = false; // 是否超时未应答（区分"没设备"与"设备报错"）
    std::string tx;       // 发出的原始字节
    std::string rx;       // 收到的原始字节
    int exception = 0;    // 0 = 无异常；1/2/3/4 见 Modbus 规范
    std::string message;  // 中文/英文可读说明
};

unsigned int Crc16(const std::string& bytes); // returns 16-bit CRC, transmitted low byte first

// Modbus RTU 主站：一个实例对应一条物理串口 + 一把互斥锁，所有事务串行化，
// 保证总线上任意时刻只有一个从站在应答。
// 与 HostLink 一样不做排队：忙时调用方阻塞在 mu_ 上，上层要自觉避免并发下发。
class RtuMaster {
public:
    bool Open(const RtuConfig& cfg, std::string& err);
    void Close();
    bool IsOpen() const { return serial_.IsOpen(); }
    const RtuConfig& Config() const { return cfg_; }

    RtuResult ReadHolding(int slave, unsigned int addr, unsigned int count);
    RtuResult ReadInput(int slave, unsigned int addr, unsigned int count);
    RtuResult WriteSingle(int slave, unsigned int addr, unsigned int value);
    RtuResult WriteMultiple(int slave, unsigned int addr, const std::vector<unsigned int>& values);

    const std::vector<unsigned int>& LastWords() const { return lastWords_; }

    void SetTraceCallback(std::function<void(const std::string&)> cb) { trace_ = std::move(cb); }
    void SetTraceEnabled(bool on) { traceEnabled_ = on; }

private:
    RtuResult Transact(int slave, const std::string& pdu, unsigned int expectWords);
    platform::SerialPort serial_;
    RtuConfig cfg_;
    std::mutex mu_;
    std::vector<unsigned int> lastWords_;
    std::function<void(const std::string&)> trace_;
    bool traceEnabled_ = true;
};

} // namespace modbus
