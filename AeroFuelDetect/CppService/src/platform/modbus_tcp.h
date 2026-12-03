#pragma once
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

namespace mbnet {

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

} // namespace mbnet
