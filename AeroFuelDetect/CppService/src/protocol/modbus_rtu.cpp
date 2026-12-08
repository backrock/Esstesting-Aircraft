#include "modbus_rtu.h"
#include <chrono>
#include <cstdio>
#include <sstream>
#include "util/logger.h"

namespace modbus {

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

static void AppendCrc(std::string& frame) {
    const unsigned int crc = Crc16(frame);
    frame.push_back(static_cast<char>(crc & 0xFF));
    frame.push_back(static_cast<char>((crc >> 8) & 0xFF));
}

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

bool RtuMaster::Open(const RtuConfig& cfg, std::string& err) {
    cfg_ = cfg;
    if (!serial_.Open(cfg.serial, err)) return false;
    util::Logger::ModbusLog().Info("ModbusRTU port open: " + platform::SerialPort::Describe(cfg.serial));
    return true;
}

void RtuMaster::Close() { serial_.Close(); }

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
            if (fn & 0x80) expectedLen = 5; // exception frame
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
        if (rx.size() > 512) break;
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
        res.exception = static_cast<unsigned char>(rx[2]);
        res.message = "exception " + std::to_string(res.exception) + ": " + ExceptionText(res.exception);
        return res;
    }
    lastWords_.clear();
    if (fn == 0x03 || fn == 0x04) {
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

RtuResult RtuMaster::ReadHolding(int slave, unsigned int addr, unsigned int count) {
    std::ostringstream pdu;
    pdu << static_cast<char>(0x03) << static_cast<char>(addr >> 8) << static_cast<char>(addr & 0xFF)
        << static_cast<char>(count >> 8) << static_cast<char>(count & 0xFF);
    return Transact(slave, pdu.str(), count);
}

RtuResult RtuMaster::ReadInput(int slave, unsigned int addr, unsigned int count) {
    std::ostringstream pdu;
    pdu << static_cast<char>(0x04) << static_cast<char>(addr >> 8) << static_cast<char>(addr & 0xFF)
        << static_cast<char>(count >> 8) << static_cast<char>(count & 0xFF);
    return Transact(slave, pdu.str(), count);
}

RtuResult RtuMaster::WriteSingle(int slave, unsigned int addr, unsigned int value) {
    std::ostringstream pdu;
    pdu << static_cast<char>(0x06) << static_cast<char>(addr >> 8) << static_cast<char>(addr & 0xFF)
        << static_cast<char>(value >> 8) << static_cast<char>(value & 0xFF);
    return Transact(slave, pdu.str(), 0);
}

RtuResult RtuMaster::WriteMultiple(int slave, unsigned int addr, const std::vector<unsigned int>& values) {
    std::ostringstream pdu;
    pdu << static_cast<char>(0x10) << static_cast<char>(addr >> 8) << static_cast<char>(addr & 0xFF)
        << static_cast<char>(values.size() >> 8) << static_cast<char>(values.size() & 0xFF)
        << static_cast<char>(values.size() * 2);
    for (unsigned int v : values) pdu << static_cast<char>(v >> 8) << static_cast<char>(v & 0xFF);
    return Transact(slave, pdu.str(), 0);
}

} // namespace modbus
