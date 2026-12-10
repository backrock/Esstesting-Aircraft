#include "modbus_loopslave.h"
#include <winsock2.h>
#include <ws2tcpip.h>
#include <cstring>
#include <chrono>
#include <map>
#pragma comment(lib, "ws2_32.lib")

namespace modbus {
namespace {

bool WsaInit(std::string* err) {
    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        if (err) *err = "WSAStartup failed";
        return false;
    }
    return true;
}

SOCKET Sock(unsigned long long h) { return static_cast<SOCKET>(h); }

} // namespace

LoopbackSlave::~LoopbackSlave() { Stop(); }

bool LoopbackSlave::Start(unsigned short port, std::string* err) {
    if (running_.load()) return true;
    if (!WsaInit(err)) return false;

    SOCKET ls = socket(AF_INET, SOCK_STREAM, 0);
    if (ls == INVALID_SOCKET) {
        if (err) *err = "loopback socket() failed";
        return false;
    }
    int reuse = 1;
    setsockopt(ls, SOL_SOCKET, SO_REUSEADDR, reinterpret_cast<const char*>(&reuse), sizeof(reuse));

    sockaddr_in addr;
    std::memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    inet_pton(AF_INET, "127.0.0.1", &addr.sin_addr);
    addr.sin_port = htons(port);

    if (bind(ls, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) == SOCKET_ERROR) {
        if (err) *err = "loopback bind() failed on port " + std::to_string(port);
        closesocket(ls);
        return false;
    }
    if (listen(ls, 4) == SOCKET_ERROR) {
        if (err) *err = "loopback listen() failed";
        closesocket(ls);
        return false;
    }
    sockaddr_in actual;
    int len = sizeof(actual);
    getsockname(ls, reinterpret_cast<sockaddr*>(&actual), &len);
    port_ = static_cast<unsigned short>(ntohs(actual.sin_port));
    ls_ = static_cast<unsigned long long>(ls);
    running_ = true;
    thread_ = std::thread(&LoopbackSlave::Loop, this);
    return true;
}

void LoopbackSlave::Stop() {
    running_ = false;
    if (ls_ != ~0ULL) {
        closesocket(Sock(ls_));
        ls_ = ~0ULL;
    }
    // Let the detached per-connection threads notice running_==false.
    for (int i = 0; i < 100 && active_.load() > 0; ++i)
        std::this_thread::sleep_for(std::chrono::milliseconds(10));
    if (thread_.joinable() && std::this_thread::get_id() != thread_.get_id()) thread_.join();
}

void LoopbackSlave::SetUnitWords(int unit, const std::vector<unsigned int>& words) {
    std::lock_guard<std::mutex> lk(mu_);
    unitWords_[unit] = words;
}

void LoopbackSlave::Loop() {
    while (running_.load()) {
        fd_set rfds;
        FD_ZERO(&rfds);
        if (ls_ == ~0ULL) break;
        FD_SET(Sock(ls_), &rfds);
        timeval tv{0, 100000};
        const int sel = static_cast<int>(select(static_cast<int>(Sock(ls_)) + 1, &rfds, nullptr, nullptr, &tv));
        if (sel <= 0) continue;
        SOCKET c = accept(Sock(ls_), nullptr, nullptr);
        if (c == INVALID_SOCKET) continue;
        // One connection per module: the hub keeps its socket open, so serving a
        // single client at a time would starve the other modules.
        std::thread(&LoopbackSlave::Serve, this, static_cast<unsigned long long>(c)).detach();
    }
}

void LoopbackSlave::Serve(unsigned long long cs) {
    SOCKET s = Sock(cs);
    active_.fetch_add(1);
    while (running_.load()) {
        fd_set rfds;
        FD_ZERO(&rfds);
        FD_SET(s, &rfds);
        timeval tv{0, 200000};
        const int sel = static_cast<int>(select(static_cast<int>(s) + 1, &rfds, nullptr, nullptr, &tv));
        if (sel <= 0) continue;

        unsigned char rx[12];
        int got = 0;
        while (got < 12 && running_.load()) {
            const int r = static_cast<int>(recv(s, reinterpret_cast<char*>(rx) + got, 12 - got, 0));
            if (r <= 0) {
                closesocket(s);
                active_.fetch_sub(1);
                return;
            }
            got += r;
        }
        if (rx[2] != 0 || rx[3] != 0) break;

        const int unit = rx[6];
        const int fc = rx[7];
        const unsigned int start = (static_cast<unsigned int>(rx[8]) << 8) | rx[9];
        const unsigned int count = (static_cast<unsigned int>(rx[10]) << 8) | rx[11];
        requests_.fetch_add(1);

        std::vector<unsigned int> words;
        bool ok = true;
        {
            std::lock_guard<std::mutex> lk(mu_);
            const auto it = unitWords_.find(unit);
            if (it == unitWords_.end()) {
                ok = false;
            } else {
                const std::vector<unsigned int>& w = it->second;
                if (start + count > w.size()) {
                    ok = false;
                } else {
                    for (unsigned int i = 0; i < count; ++i) words.push_back(w[start + i]);
                }
            }
        }

        unsigned char tx[300];
        int n = 0;
        tx[n++] = rx[0];
        tx[n++] = rx[1];
        tx[n++] = 0;
        tx[n++] = 0;
        if (!ok) {
            tx[n++] = 0; tx[n++] = 3;
            tx[n++] = static_cast<unsigned char>(unit);
            tx[n++] = static_cast<unsigned char>(fc | 0x80);
            tx[n++] = 0x02;
        } else {
            const int len = 3 + static_cast<int>(words.size()) * 2;
            tx[n++] = static_cast<unsigned char>((len >> 8) & 0xFF);
            tx[n++] = static_cast<unsigned char>(len & 0xFF);
            tx[n++] = static_cast<unsigned char>(unit);
            tx[n++] = static_cast<unsigned char>(fc);
            tx[n++] = static_cast<unsigned char>(words.size() * 2);
            for (unsigned int w : words) {
                tx[n++] = static_cast<unsigned char>((w >> 8) & 0xFF);
                tx[n++] = static_cast<unsigned char>(w & 0xFF);
            }
        }
        if (send(s, reinterpret_cast<const char*>(tx), n, 0) != n) break;
    }
    closesocket(s);
    active_.fetch_sub(1);
}

} // namespace modbus






