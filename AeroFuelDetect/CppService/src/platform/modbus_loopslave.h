#pragma once
// Loopback Modbus TCP slave: used by the self test only (--selftest). The
// shipped product only reads the real modules. Answers FC 03/04 with canned words.
#include <atomic>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace mbnet {

class LoopbackSlave {
public:
    LoopbackSlave() = default;
    ~LoopbackSlave();
    LoopbackSlave(const LoopbackSlave&) = delete;
    LoopbackSlave& operator=(const LoopbackSlave&) = delete;

    // Binds 127.0.0.1:port (0 = pick a free port, read back via Port()).
    bool Start(unsigned short port, std::string* err);
    void Stop();
    unsigned short Port() const { return port_; }
    int Requests() const { return requests_.load(); }

    // Words returned for this unit id; a request outside the array gets exception 0x02.
    void SetUnitWords(int unit, const std::vector<unsigned int>& words);

private:
    void Loop();
    void Serve(unsigned long long sock);

    unsigned long long ls_ = ~0ULL;
    unsigned short port_ = 0;
    std::thread thread_;
    std::atomic<bool> running_{false};
    std::atomic<int> requests_{0};
    std::atomic<int> active_{0};
    std::mutex mu_;
    std::map<int, std::vector<unsigned int>> unitWords_;
};

} // namespace mbnet



