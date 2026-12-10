#pragma once
// ============================================================================
// Modbus TCP 主站（只用到 FC3 读保持寄存器 / FC4 读输入寄存器）
// ----------------------------------------------------------------------------
// 现场总线上有两块以太网 I/O 模块（老 LabVIEW 每 ~400 ms 轮询一次，
// 旧 .NET 程序完全没碰过它们）：
//   PT100 模块：8 个输入寄存器，原始值 / 100 = ℃（有符号 16 位）
//   模拟量模块：16 个输入寄存器，ch0 = 压力，ch8 = 质量流量
// 两块都是从站 192.168.1.x:502、unit id = 1、功能码 04。
//
// 与 Modbus RTU 的差别：没有 CRC（TCP 层自带校验），换成 MBAP 头（7 字节）：
//   事务号(2) + 协议号(2)=0 + 长度(2) + 单元号(1) + PDU
// 事务号自增，应答必须同号；不等号说明是上一条的迟到应答，要丢弃。
//
// 全部跑在 WPF 进程内（不经过 C++ 服务、不走 IPC），这是刻意的：
// 曲线（压力/流量/温度）只认这条 Modbus TCP 实测通道，
// 不允许用 PLC 的 DM 寄存器值冒充（现场明确要求）。
// ============================================================================
// Modbus TCP master (FC 3 / FC 4).
//
// The bench has two Ethernet I/O modules that the old LabVIEW block polled every
// ~400 ms and the original .NET software never touched:
//   PT100 module   : 8 input registers, raw/100 -> degC   (signed 16 bit)
//   Analog module  : 16 input registers (ch0 = pressure, ch8 = mass flow)
// Both are plain Modbus TCP slaves on 192.168.1.x:502, unit id 1, function 04.
// Everything runs inside the WPF process (no service, no IPC).
#include <string>
#include <utility>
#include <vector>

namespace modbus {

// 一个 TCP 连接 = 一个从站地址（ip:port）。不可拷贝，只能移动（socket 句柄唯一）。
// 断开重连由上层（WPF 的采集循环）负责，这里只做单次事务。
class Client {
public:
    Client() = default;
    ~Client();
    Client(const Client&) = delete;
    Client& operator=(const Client&) = delete;
    Client(Client&& o) noexcept
        : sock_(o.sock_), tid_(o.tid_), ip_(std::move(o.ip_)), port_(o.port_) {
        o.sock_ = ~0ULL;
    }
    Client& operator=(Client&& o) noexcept {
        if (this != &o) {
            Close();
            sock_ = o.sock_;
            tid_ = o.tid_;
            ip_ = std::move(o.ip_);
            port_ = o.port_;
            o.sock_ = ~0ULL;
        }
        return *this;
    }

    bool Connect(const std::string& ip, int port, int timeoutMs, std::string* err);
    void Close();
    bool Connected() const;

    // Reads `count` 16-bit registers starting at `start` with function `fc`
    // (3 = holding, 4 = input). Values are returned as raw big-endian words.
    bool ReadRegisters(int unit, int fc, unsigned int start, unsigned int count,
                       std::vector<unsigned int>& out, std::string* err, int timeoutMs = 800);

    // "tid=1 unit=1 fc=04 start=0 count=8 len=12" style diagnostic of the ADU.
    static std::string PreviewFrame(int unit, int fc, unsigned int start, unsigned int count,
                                    unsigned int tid = 1);

private:
    // SOCKET is an unsigned 64-bit handle on x64; kept as an opaque integer so
    // this header does not have to drag winsock2.h into every translation unit.
    unsigned long long sock_ = ~0ULL;
    unsigned int tid_ = 0;
    std::string ip_;
    int port_ = 502;
};

} // namespace modbus
