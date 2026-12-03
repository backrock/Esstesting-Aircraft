#pragma once
// Win32 serial port wrapper: no third-party dependency.
#include <string>

namespace platform {

struct SerialConfig {
    std::string port = "COM2";     // "COM1" .. "COM256"
    int baud = 9600;
    int dataBits = 7;
    char parity = 'E';             // 'N' none, 'E' even, 'O' odd
    int stopBits = 1;              // 1 or 2
    int readTimeoutMs = 500;       // total timeout for one ReadExact call
    int writeTimeoutMs = 500;
    bool rtsCts = false;
    bool dtrDsr = false;
};

class SerialPort {
public:
    SerialPort() = default;
    ~SerialPort();

    bool Open(const SerialConfig& cfg, std::string& err);
    void Close();
    bool IsOpen() const { return handle_ != nullptr; }
    const SerialConfig& Config() const { return cfg_; }

    bool Write(const std::string& bytes, std::string& err);
    // Reads exactly n bytes or fails on timeout.
    bool ReadExact(size_t n, std::string& out, std::string& err);
    // Collects whatever arrives until the line goes quiet for idleMs (or totalMs is
    // reached). Needed by the ASCII probes (#AA\r / $AA2\r) and by bus sweeps where
    // the answer length is not known in advance.
    bool ReadIdle(std::string& out, int idleMs, int totalMs, std::string& err);
    // Discards pending input.
    void FlushInput();

    static std::string Describe(const SerialConfig& cfg);

private:
    void* handle_ = nullptr; // HANDLE
    SerialConfig cfg_;
};

// Enumerates available COM ports: returns "COM1;COM3;..." (for logs / diagnostics).
std::string EnumeratePorts();

} // namespace platform
