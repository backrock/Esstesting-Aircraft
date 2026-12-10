// =============================================================================
// Modbus RTU 主站实现（中文速读说明）
//
// 一帧的组成：
//   从站号(1B) + 功能码(1B) + 数据(NB) + CRC16(2B，低字节在前)
//   - 0x03 读保持寄存器：请求 addr(2)+count(2)；应答 byteCount(1)+数据(2*count)
//   - 0x04 读输入寄存器：同上，区别只是寄存器区不同（仪表常把实测值放这里）
//   - 0x06 写单个寄存器：请求 addr(2)+value(2)；应答是请求原样回显（8 字节）
//   - 0x10 写多个寄存器：请求 addr(2)+count(2)+byteCount(1)+数据；应答 8 字节
//
// 应答判定顺序（任何一步失败都会带中文原因返回，不再继续解析）：
//   1) 长度够不够（<5 字节直接判短帧/超时）
//   2) CRC 对不对（不对说明线上有干扰或波特率/校验位不匹配）
//   3) 功能码最高位是否为 1（是则是对端异常应答，异常码放进 exception）
//   4) 读类应答的字数是否等于请求数（不等说明设备截断或地址越界）
//
// 本文件不含业务语义：哪个寄存器是温度、哪个是流量，由 modbus_hub.cpp
// 和配置文件（service.json 的 points 段）决定。
// =============================================================================
#include "modbus_rtu.h"
#include <chrono>
#include <cstdio>
#include <sstream>
#include "util/logger.h"

namespace modbus {

// 标准 Modbus CRC16：初值 0xFFFF，多项式 0xA001（0x8005 反转），逐位右移。
// 传输时低字节先发，高字节后发，所以 AppendCrc 是先 push 低字节。
unsigned int Crc16(const std::string& bytes) {
    unsigned int crc = 0xFFFF;
    for (unsigned char c : bytes) {
        crc ^= static_cast<unsigned int>(c);
        for (int i = 0; i < 8; ++i) {
            if (crc & 1) crc = (crc >> 1) ^ 0xA001;
            else crc >>= 1;
        }
    }
    return crc & 0xFFFF;
}

// 在帧尾追加 CRC 两字节（低字节在前）。
static void AppendCrc(std::string& frame) {
    const unsigned int crc = Crc16(frame);
    frame.push_back(static_cast<char>(crc & 0xFF));
    frame.push_back(static_cast<char>((crc >> 8) & 0xFF));
}

// Modbus 规范里的异常码转人话，用于日志与界面提示。
// 现场最常见的是 2（地址不在仪表支持范围）和 4（仪表自身故障）。
static std::string ExceptionText(int code) {
    switch (code) {
    case 1: return "illegal function";
    case 2: return "illegal data address";
    case 3: return "illegal data value";
    case 4: return "slave device failure";
    case 6: return "slave device busy";
    default: return "unknown exception";
    }
}

// 打开串口。注意：RTU 与 PLC 的 Host Link 必须用两个不同串口，
// 同一串口挂两套协议会在总线上互相打断（现场排查过）。
bool RtuMaster::Open(const RtuConfig& cfg, std::string& err) {
    cfg_ = cfg;
    if (!serial_.Open(cfg.serial, err)) return false;
    util::Logger::ModbusLog().Info("ModbusRTU port open: " + platform::SerialPort::Describe(cfg.serial));
    return true;
}

void RtuMaster::Close() { serial_.Close(); }

// 一次完整事务：加锁 -> 组帧（从站号 + PDU + CRC）-> 发 -> 按预期长度收 -> 校验解析。
// 收帧不靠"等固定字节数"，而是先读前 3 个字节推断应答类型，再算期望长度，
// 这样同一段代码能兼容 03/04/06/10 和异常应答，不会多读也不会少读。
RtuResult RtuMaster::Transact(int slave, const std::string& pdu, unsigned int expectWords) {
    std::lock_guard<std::mutex> lk(mu_);
    RtuResult res;
    std::string frame;
    frame.push_back(static_cast<char>(slave & 0xFF));
    frame += pdu;
    AppendCrc(frame);
    res.tx = frame;

    std::string err;
    serial_.FlushInput();
    if (!serial_.Write(frame, err)) {
        res.message = "write failed: " + err;
        return res;
    }
    if (traceEnabled_ && trace_) trace_("TX " + util::frameToText(frame));

    // Expected response: slave + function + [byteCount + data | addr + value] + crc(2)
    const auto deadline = std::chrono::steady_clock::now() +
                          std::chrono::milliseconds(cfg_.responseTimeoutMs);
    std::string rx;
    unsigned int expectedLen = 0;
    while (std::chrono::steady_clock::now() < deadline) {
        std::string chunk;
        if (!serial_.ReadExact(1, chunk, err)) break;
        rx += chunk;
        if (expectedLen == 0 && rx.size() >= 2) {
            const unsigned char fn = static_cast<unsigned char>(rx[1]);
            if (fn & 0x80) expectedLen = 5; // 异常应答固定 5 字节：从站+功能码|80+异常码+CRC
            else if (rx.size() >= 3) {
                const unsigned char fnBase = fn;
                if (fnBase == 0x03 || fnBase == 0x04) {
                    expectedLen = 3 + static_cast<unsigned>(static_cast<unsigned char>(rx[2])) + 2;
                } else if (fnBase == 0x06 || fnBase == 0x10) {
                    expectedLen = 8;
                } else {
                    expectedLen = 8;
                }
            }
        }
        if (expectedLen && rx.size() >= expectedLen) break;
        if (rx.size() > 512) break;   // 防跑飞：正常帧最长不过几十字节
    }
    if (traceEnabled_ && trace_) trace_("RX " + util::frameToText(rx));
    res.rx = rx;
    if (rx.size() < 5) {
        res.timedOut = (rx.empty());
        res.message = rx.empty() ? "no response (timeout)" : "short response";
        return res;
    }
    // CRC check
    const std::string body = rx.substr(0, rx.size() - 2);
    const unsigned int crcRx = static_cast<unsigned int>(static_cast<unsigned char>(rx[rx.size() - 2])) |
                               (static_cast<unsigned int>(static_cast<unsigned char>(rx[rx.size() - 1])) << 8);
    const unsigned int crcCalc = Crc16(body);
    if (crcRx != crcCalc) {
        res.message = "CRC mismatch";
        return res;
    }
    const unsigned char fn = static_cast<unsigned char>(rx[1]);
    if (fn & 0x80) {
        // 对端明确报错：把异常码单独带出去，界面可以提示"仪表不支持该地址"之类。
        res.exception = static_cast<unsigned char>(rx[2]);
        res.message = "exception " + std::to_string(res.exception) + ": " + ExceptionText(res.exception);
        return res;
    }
    lastWords_.clear();
    if (fn == 0x03 || fn == 0x04) {
        // 读应答：byteCount 后面的每 2 字节一个寄存器，高字节在前（与 RTU 大端一致）。
        const unsigned int n = static_cast<unsigned char>(rx[2]);
        for (unsigned int i = 0; i + 1 < n; i += 2) {
            const unsigned int v = (static_cast<unsigned int>(static_cast<unsigned char>(rx[3 + i])) << 8) |
                                   static_cast<unsigned int>(static_cast<unsigned char>(rx[4 + i]));
            lastWords_.push_back(v);
        }
        if (expectWords && lastWords_.size() != expectWords) {
            res.message = "word count mismatch: expect " + std::to_string(expectWords) +
                          " got " + std::to_string(lastWords_.size());
            return res;
        }
    }
    res.ok = true;
    res.message = "ok";
    return res;
}

// 0x03 读保持寄存器：仪表参数/设定值多在这里（如 DT3 的 PV/SV）。
RtuResult RtuMaster::ReadHolding(int slave, unsigned int addr, unsigned int count) {
    std::ostringstream pdu;
    pdu << static_cast<char>(0x03) << static_cast<char>(addr >> 8) << static_cast<char>(addr & 0xFF)
        << static_cast<char>(count >> 8) << static_cast<char>(count & 0xFF);
    return Transact(slave, pdu.str(), count);
}

// 0x04 读输入寄存器：ADAM/U23 的实测通道值通常挂在这个区（只读，改不了）。
RtuResult RtuMaster::ReadInput(int slave, unsigned int addr, unsigned int count) {
    std::ostringstream pdu;
    pdu << static_cast<char>(0x04) << static_cast<char>(addr >> 8) << static_cast<char>(addr & 0xFF)
        << static_cast<char>(count >> 8) << static_cast<char>(count & 0xFF);
    return Transact(slave, pdu.str(), count);
}

// 0x06 写单个寄存器：写设定值时用；应答没有数据，所以 expectWords=0。
RtuResult RtuMaster::WriteSingle(int slave, unsigned int addr, unsigned int value) {
    std::ostringstream pdu;
    pdu << static_cast<char>(0x06) << static_cast<char>(addr >> 8) << static_cast<char>(addr & 0xFF)
        << static_cast<char>(value >> 8) << static_cast<char>(value & 0xFF);
    return Transact(slave, pdu.str(), 0);
}

// 0x10 写多个寄存器：连续写一组设定值（如批量下发 PID 参数）。byteCount = 字数 × 2。
RtuResult RtuMaster::WriteMultiple(int slave, unsigned int addr, const std::vector<unsigned int>& values) {
    std::ostringstream pdu;
    pdu << static_cast<char>(0x10) << static_cast<char>(addr >> 8) << static_cast<char>(addr & 0xFF)
        << static_cast<char>(values.size() >> 8) << static_cast<char>(values.size() & 0xFF)
        << static_cast<char>(values.size() * 2);
    for (unsigned int v : values) pdu << static_cast<char>(v >> 8) << static_cast<char>(v & 0xFF);
    return Transact(slave, pdu.str(), 0);
}

} // namespace modbus
