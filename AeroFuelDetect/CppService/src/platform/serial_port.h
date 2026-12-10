#pragma once
// ============================================================================
// 串口封装（Win32 CreateFile + ReadFile/WriteFile，不依赖第三方库）
// ----------------------------------------------------------------------------
// 全工程的串口访问都从这里出，上层协议（HostLink / Modbus RTU / ASCII 探针）
// 只关心"给我字节"，不关心 DCB、超时结构、事件掩码这些 Win32 细节。
//
// 现场两个易踩的点：
//   1) 同一 COM 口被别的进程（旧 VB 程序、串口助手）占着时，Open 会报"拒绝访问"，
//      先关掉占用方再开，本程序不会抢占。
//   2) 波特率/校验位必须和仪表一致：PLC 用 7E1（见 service.json），
//      多数 Modbus 仪表用 8N1；改成 8N1 后要同步改 instrument 段的串口配置。
// ============================================================================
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
