#pragma once
// ============================================================================
// 回环 Modbus TCP 从站（仅自检 --selftest 使用）
// ----------------------------------------------------------------------------
// 作用：在没有真实以太网模块的电脑上，模拟两块 I/O 模块的应答，
// 让自检能验证"组帧 -> 收发 -> 解析 -> 换算"整条链路。
// 正式程序（现场运行）不会启动它，只读真实模块。
//
// 应答规则：FC3/FC4 返回 SetUnitWords 预置的字数组；
// 请求的单元号没有预置数据、或地址/字数越界时，回异常码 0x02（非法地址）。
// ============================================================================
// Loopback Modbus TCP slave: used by the self test only (--selftest). The
// shipped product only reads the real modules. Answers FC 03/04 with canned words.
#include <atomic>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace modbus {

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

} // namespace modbus



