#pragma once
// Modbus RTU master: 0x03 read holding, 0x04 read input, 0x06 write single register,
// 0x10 write multiple registers. Used for ADAM-4000/5000 (Modbus mode) and Delta DT3.
#include <string>
#include <vector>
#include <mutex>
#include <functional>
#include "platform/serial_port.h"

namespace modbus {

struct RtuConfig {
    platform::SerialConfig serial;
    int responseTimeoutMs = 500;
    int retries = 2;
};

struct RtuResult {
    bool ok = false;
    bool timedOut = false;
    std::string tx;       // raw bytes
    std::string rx;
    int exception = 0;    // 0 = none
    std::string message;
};

unsigned int Crc16(const std::string& bytes); // returns 16-bit CRC, transmitted low byte first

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
