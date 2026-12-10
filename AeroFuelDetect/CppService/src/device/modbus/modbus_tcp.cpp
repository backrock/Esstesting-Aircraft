// =============================================================================
// Modbus TCP 客户端实现。文件结构：
//   WSAStartup 单例（进程内只需一次） / select 等待可读 / Connect / ReadRegisters
//
// 现场踩过的坑（代码里已固化处理）：
//   - 应答必须校验事务号：老版本没校验，超时后的迟到应答会被当成新数据，
//     界面上表现为"压力小数值自己乱跳"。
//   - 异常应答（功能码 | 0x80）只报错、不断连接：从站活着，只是不认这个地址。
//   - 收发超时或对端断开时关闭 socket，让上层下一轮重新 Connect。
// =============================================================================
#include "modbus_tcp.h"
#include <winsock2.h>
#include <ws2tcpip.h>
#include <cstring>
#include <map>
#include <mutex>
#include <sstream>
#pragma comment(lib, "ws2_32.lib")

namespace modbus {
namespace {

std::mutex g_wsaMu;
bool g_wsaOk = false;

// WSA 初始化只做一次，多线程安全（全局锁 + 布尔标记）。
bool WsaInit(std::string* err) {
    std::lock_guard<std::mutex> lk(g_wsaMu);
    if (g_wsaOk) return true;
    WSADATA wsa;
    const int rc = WSAStartup(MAKEWORD(2, 2), &wsa);
    if (rc != 0) {
        if (err) *err = "WSAStartup failed, code=" + std::to_string(rc);
        return false;
    }
    g_wsaOk = true;
    return true;
}

SOCKET Sock(unsigned long long h) { return static_cast<SOCKET>(h); }

// select() 等 socket 可读，返回 >0 表示有数据可收（用于给 recv 加超时）。
int WaitReadable(SOCKET s, int timeoutMs) {
    fd_set rfds;
    FD_ZERO(&rfds);
    FD_SET(s, &rfds);
    timeval tv;
    tv.tv_sec = timeoutMs / 1000;
    tv.tv_usec = (timeoutMs % 1000) * 1000;
    return static_cast<int>(select(static_cast<int>(s) + 1, &rfds, nullptr, nullptr, &tv));
}

} // namespace

Client::~Client() { Close(); }

bool Client::Connected() const { return sock_ != ~0ULL; }

void Client::Close() {
    if (sock_ != ~0ULL) {
        closesocket(Sock(sock_));
        sock_ = ~0ULL;
    }
}

// 连接从站：先非阻塞 connect + select 等 timeoutMs，避免在断网时卡死在 connect 里。
// 连上后切回阻塞模式，并设置 SO_RCVTIMEO 兜底，防止从站在半帧时卡死。
bool Client::Connect(const std::string& ip, int port, int timeoutMs, std::string* err) {
    Close();
    if (!WsaInit(err)) return false;

    sockaddr_in addr;
    std::memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_port = htons(static_cast<unsigned short>(port));
    if (inet_pton(AF_INET, ip.c_str(), &addr.sin_addr) != 1) {
        if (err) *err = "bad ip: " + ip;
        return false;
    }

    SOCKET s = socket(AF_INET, SOCK_STREAM, 0);
    if (s == INVALID_SOCKET) {
        if (err) *err = "socket() failed, code=" + std::to_string(WSAGetLastError());
        return false;
    }
    u_long nonBlocking = 1;
    ioctlsocket(s, FIONBIO, &nonBlocking);
    const int rc = connect(s, reinterpret_cast<sockaddr*>(&addr), sizeof(addr));
    if (rc == SOCKET_ERROR) {
        if (WSAGetLastError() != WSAEWOULDBLOCK) {
            if (err) *err = "connect() failed, code=" + std::to_string(WSAGetLastError());
            closesocket(s);
            return false;
        }
        fd_set wfds;
        FD_ZERO(&wfds);
        FD_SET(s, &wfds);
        timeval tv;
        tv.tv_sec = timeoutMs / 1000;
        tv.tv_usec = (timeoutMs % 1000) * 1000;
        const int sel = static_cast<int>(select(static_cast<int>(s) + 1, nullptr, &wfds, nullptr, &tv));
        if (sel <= 0) {
            if (err) *err = "connect timeout (" + std::to_string(timeoutMs) + " ms) " + ip + ":" + std::to_string(port);
            closesocket(s);
            return false;
        }
        int soErr = 0;
        int soLen = sizeof(soErr);
        getsockopt(s, SOL_SOCKET, SO_ERROR, reinterpret_cast<char*>(&soErr), &soLen);
        if (soErr != 0) {
            if (err) *err = "connect refused, code=" + std::to_string(soErr);
            closesocket(s);
            return false;
        }
    }
    nonBlocking = 0;
    ioctlsocket(s, FIONBIO, &nonBlocking);
    // Small receive buffer timeout so a slave that dies mid-frame cannot block us.
    DWORD rcv = static_cast<DWORD>(timeoutMs);
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&rcv), sizeof(rcv));

    sock_ = static_cast<unsigned long long>(s);
    ip_ = ip;
    port_ = port;
    return true;
}

std::string Client::PreviewFrame(int unit, int fc, unsigned int start, unsigned int count, unsigned int tid) {
    std::ostringstream os;
    os << "MBAP tid=" << tid << " proto=0 unit=" << unit << " fc=0x" << (fc < 16 ? "0" : "") << std::hex << fc
       << std::dec << " start=" << start << " count=" << count << " adu_len=" << (12) << " reply_len="
       << (9 + 2 * count);
    return os.str();
}

// 只读一次寄存器批次（FC3/FC4）。count 上限 125（Modbus 规范 253 字节 PDU 的极限）。
// 步骤：组 12 字节 ADU -> send -> 先收 9 字节头推断总长 -> 收满 -> 校验事务号/单元号/
// 协议号/功能码/字节数 -> 按大端拼装 16 位字。
// 返回 false 时 out 已清空，err 里有中文原因；连接是否保留视失败类型而定（见注释）。
bool Client::ReadRegisters(int unit, int fc, unsigned int start, unsigned int count,
                           std::vector<unsigned int>& out, std::string* err, int timeoutMs) {
    out.clear();
    if (!Connected()) {
        if (err) *err = "not connected";
        return false;
    }
    if (count == 0 || count > 125) {
        if (err) *err = "illegal count " + std::to_string(count);
        return false;
    }

    unsigned char tx[12] = {0};
    ++tid_;
    tx[0] = static_cast<unsigned char>((tid_ >> 8) & 0xFF);
    tx[1] = static_cast<unsigned char>(tid_ & 0xFF);
    tx[2] = 0; tx[3] = 0;                       // protocol id = Modbus
    tx[4] = 0; tx[5] = 6;                       // PDU length
    tx[6] = static_cast<unsigned char>(unit & 0xFF);
    tx[7] = static_cast<unsigned char>(fc & 0xFF);
    tx[8] = static_cast<unsigned char>((start >> 8) & 0xFF);
    tx[9] = static_cast<unsigned char>(start & 0xFF);
    tx[10] = static_cast<unsigned char>((count >> 8) & 0xFF);
    tx[11] = static_cast<unsigned char>(count & 0xFF);

    SOCKET s = Sock(sock_);
    if (send(s, reinterpret_cast<const char*>(tx), sizeof(tx), 0) != static_cast<int>(sizeof(tx))) {
        if (err) *err = "send failed, code=" + std::to_string(WSAGetLastError());
        Close();
        return false;
    }

    unsigned char rx[512];
    int got = 0;
    // Two-phase read: 9-byte MBAP+PDU header first, then the data bytes. An
    // exception reply is only 9 bytes long, so the expected size cannot be
    // derived from the request alone.
    int want = 9;
    bool sized = false;
    while (got < want) {
        if (WaitReadable(s, timeoutMs) <= 0) {
            if (err) *err = "response timeout (" + std::to_string(timeoutMs) + " ms)";
            Close();
            return false;
        }
        const int r = static_cast<int>(recv(s, reinterpret_cast<char*>(rx) + got, 512 - got, 0));
        if (r <= 0) {
            if (err) *err = "connection closed by peer (recv=" + std::to_string(r) + ")";
            Close();
            return false;
        }
        got += r;
        if (!sized && got >= 9) {
            sized = true;
            want = (rx[7] & 0x80) ? 9 : 9 + static_cast<int>(rx[8]);
        }
    }

    // MBAP sanity: the reply must carry the same transaction id and unit id as the
    // request. Without this check a stale reply from a previous (timed-out) frame
    // would be accepted as fresh data - exactly the "small decimals keep moving"
    // symptom seen on site.
    const unsigned int tidSent = tid_;
    const unsigned int tidBack = (static_cast<unsigned int>(rx[0]) << 8) | rx[1];
    if (tidBack != (tidSent & 0xFFFF)) {
        if (err) *err = "transaction id mismatch: sent " + std::to_string(tidSent & 0xFFFF) +
                        " got " + std::to_string(tidBack) + " (stale reply)";
        Close();
        return false;
    }
    if (static_cast<int>(rx[6]) != (unit & 0xFF)) {
        if (err) *err = "unit id mismatch: sent " + std::to_string(unit) + " got " + std::to_string(rx[6]);
        Close();
        return false;
    }
    if (rx[2] != 0 || rx[3] != 0) {
        if (err) *err = "bad protocol id in reply";
        Close();
        return false;
    }
    const int replyFc = rx[7];
    if (replyFc & 0x80) {
        // An exception reply means the slave is alive: keep the socket open.
        if (err) *err = "modbus exception 0x" + std::to_string(rx[8]) + " for unit " + std::to_string(unit);
        return false;
    }
    if (replyFc != fc) {
        if (err) *err = "fc mismatch: sent " + std::to_string(fc) + " got " + std::to_string(replyFc);
        Close();
        return false;
    }
    const int byteCount = rx[8];
    if (byteCount != static_cast<int>(count) * 2) {
        if (err) *err = "byte count mismatch: " + std::to_string(byteCount) + " vs " + std::to_string(count * 2);
        Close();
        return false;
    }
    for (unsigned int i = 0; i < count; ++i) {
        const unsigned int w = (static_cast<unsigned int>(rx[9 + i * 2]) << 8) | rx[10 + i * 2];
        out.push_back(w);
    }
    return true;
}

} // namespace modbus

