// ---------------------------------------------------------------------------
// slave20_test.exe —— 独立 Modbus TCP 客户端测试工具（不参与正式功能）
//
// 用途：读同事 APP 在 192.168.1.20:502 暴露的从站，验证 24 个保持寄存器能否
//       正常拿到并换算。本文件不在 src\ 下，不会被 build.ps1 / vcxproj 编进
//       CommonLib.dll 或 CppService.exe。
//
// 默认口径：unit=1、FC03、起始 0、数量 24
//   40001~40008  压力反馈1~8
//   40009~40016  流量反馈1~8
//   40017~40024  温度反馈1~8
//
// 用法：
//   slave20_test.exe                       // 读 192.168.1.20:502 的 24 字
//   slave20_test.exe --ip 127.0.0.1        // 同机回环（APP 与本工具同一台电脑时）
//   slave20_test.exe --watch 30            // 连续读 30 秒，每 500 ms 一行
//   slave20_test.exe --csv out.csv         // 另外落一份明细 CSV
//   slave20_test.exe --hex                 // 打印 TX/RX 原始报文
// ---------------------------------------------------------------------------

#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#pragma comment(lib, "ws2_32.lib")

namespace {

const int kTimeoutMs = 800;

struct Options {
    // 实际部署时从站 APP 与本工具在同一台机器上，默认走回环。
    std::string ip = "127.0.0.1";
    int port = 502;
    int unit = 1;
    int fc = 3;          // 03 保持寄存器 / 04 输入寄存器
    int start = 0;       // Modbus 字地址，0 == 40001
    int count = 24;
    int watch_sec = 0;   // 0 = 只读一次
    bool show_hex = false;
    std::string csv;
};

std::string HexDump(const unsigned char* p, int n)
{
    std::string s;
    char buf[4];
    for (int i = 0; i < n; ++i) {
        std::snprintf(buf, sizeof(buf), "%02X", p[i]);
        if (!s.empty()) s += ' ';
        s += buf;
    }
    return s;
}

bool Connect(SOCKET& out, const std::string& ip, int port, std::string& err)
{
    SOCKET s = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) { err = "socket() 失败"; return false; }

    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(static_cast<unsigned short>(port));
    if (::inet_pton(AF_INET, ip.c_str(), &addr.sin_addr) != 1) {
        err = "IP 地址格式不对: " + ip;
        ::closesocket(s);
        return false;
    }

    // 非阻塞 connect + select，保证连接超时可控。
    u_long nonblock = 1;
    ::ioctlsocket(s, FIONBIO, &nonblock);

    int rc = ::connect(s, reinterpret_cast<sockaddr*>(&addr), sizeof(addr));
    if (rc == SOCKET_ERROR) {
        if (::WSAGetLastError() != WSAEWOULDBLOCK) {
            err = "connect 失败, WSA=" + std::to_string(::WSAGetLastError());
            ::closesocket(s);
            return false;
        }
        fd_set wf, ef;
        FD_ZERO(&wf); FD_SET(s, &wf);
        FD_ZERO(&ef); FD_SET(s, &ef);
        timeval tv{ kTimeoutMs / 1000, (kTimeoutMs % 1000) * 1000 };
        int sel = ::select(0, nullptr, &wf, &ef, &tv);
        if (sel <= 0) {
            err = "连接超时(" + std::to_string(kTimeoutMs) + " ms)";
            ::closesocket(s);
            return false;
        }
        int soerr = 0, len = sizeof(soerr);
        ::getsockopt(s, SOL_SOCKET, SO_ERROR, reinterpret_cast<char*>(&soerr), &len);
        if (soerr != 0) {
            err = "connect 失败, SO_ERROR=" + std::to_string(soerr);
            ::closesocket(s);
            return false;
        }
    }

    nonblock = 0;
    ::ioctlsocket(s, FIONBIO, &nonblock);
    DWORD tmo = kTimeoutMs;
    ::setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&tmo), sizeof(tmo));
    ::setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<const char*>(&tmo), sizeof(tmo));

    out = s;
    return true;
}

bool SendAll(SOCKET s, const unsigned char* p, int n)
{
    int sent = 0;
    while (sent < n) {
        int rc = ::send(s, reinterpret_cast<const char*>(p + sent), n - sent, 0);
        if (rc <= 0) return false;
        sent += rc;
    }
    return true;
}

// 读够 n 字节；失败返回 false
bool RecvAll(SOCKET s, unsigned char* p, int n)
{
    int got = 0;
    while (got < n) {
        int rc = ::recv(s, reinterpret_cast<char*>(p + got), n - got, 0);
        if (rc <= 0) return false;
        got += rc;
    }
    return true;
}

struct ReadResult {
    bool ok = false;
    std::string error;
    int rtt_ms = 0;
    std::vector<uint16_t> values;
    std::string tx_hex;
    std::string rx_hex;
};

ReadResult ReadRegisters(SOCKET s, const Options& o)
{
    ReadResult r;

    unsigned char tx[12];
    const uint16_t tid = static_cast<uint16_t>(::GetTickCount());
    tx[0] = static_cast<unsigned char>(tid >> 8);
    tx[1] = static_cast<unsigned char>(tid & 0xFF);
    tx[2] = 0x00; tx[3] = 0x00;                       // protocol id
    tx[4] = 0x00; tx[5] = 0x06;                       // length = unit + pdu(5)
    tx[6] = static_cast<unsigned char>(o.unit & 0xFF);
    tx[7] = static_cast<unsigned char>(o.fc);
    tx[8] = static_cast<unsigned char>((o.start >> 8) & 0xFF);
    tx[9] = static_cast<unsigned char>(o.start & 0xFF);
    tx[10] = static_cast<unsigned char>((o.count >> 8) & 0xFF);
    tx[11] = static_cast<unsigned char>(o.count & 0xFF);
    r.tx_hex = HexDump(tx, sizeof(tx));

    auto t0 = std::chrono::steady_clock::now();
    if (!SendAll(s, tx, sizeof(tx))) {
        r.error = "发送失败";
        return r;
    }

    unsigned char head[7];
    if (!RecvAll(s, head, 7)) {
        r.error = "应答超时/断链(" + std::to_string(kTimeoutMs) + " ms)";
        return r;
    }
    const int body_len = (head[4] << 8 | head[5]) - 1;   // 去掉 unit 自身
    if (body_len <= 0 || body_len > 260) {
        r.error = "MBAP 长度异常: " + std::to_string(body_len);
        return r;
    }
    std::vector<unsigned char> body(body_len);
    if (!RecvAll(s, body.data(), body_len)) {
        r.error = "PDU 收不全";
        return r;
    }
    r.rtt_ms = static_cast<int>(
        std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::steady_clock::now() - t0).count());

    std::vector<unsigned char> whole;
    whole.insert(whole.end(), head, head + 7);
    whole.insert(whole.end(), body.begin(), body.end());
    r.rx_hex = HexDump(whole.data(), static_cast<int>(whole.size()));

    const unsigned char fc = body[0];
    if (fc & 0x80) {
        const int code = (body_len >= 2) ? body[1] : -1;
        r.error = "从站异常应答 code=0x" + std::to_string(code);
        return r;
    }
    if (body_len < 2) {
        r.error = "PDU 过短";
        return r;
    }
    const int bytes = body[1];
    const int regs = bytes / 2;
    if (regs <= 0 || body_len < 2 + bytes) {
        r.error = "数据长度不符: bytes=" + std::to_string(bytes);
        return r;
    }
    r.values.resize(regs);
    for (int i = 0; i < regs; ++i) {
        r.values[i] = static_cast<uint16_t>((body[2 + i * 2] << 8) | body[3 + i * 2]);
    }
    r.ok = true;
    return r;
}

const char* RegisterName(int idx)
{
    static char buf[32];
    if (idx < 8) { std::snprintf(buf, sizeof(buf), "压力反馈%d", idx + 1); }
    else if (idx < 16) { std::snprintf(buf, sizeof(buf), "流量反馈%d", idx - 7); }
    else if (idx < 24) { std::snprintf(buf, sizeof(buf), "温度反馈%d", idx - 15); }
    else { std::snprintf(buf, sizeof(buf), "寄存器%d", idx + 1); }
    return buf;
}

void PrintTable(const Options& o, const ReadResult& r)
{
    std::printf("\n%d 个字明细（起始 %d，unit=%d，FC%02d）：\n\n", static_cast<int>(r.values.size()),
                o.start, o.unit, o.fc);
    std::printf("序号  寄存器   原始      十进制      /10       /100   名称\n");
    std::printf("----  -------  --------  ---------  --------  ------  ------------\n");
    for (size_t i = 0; i < r.values.size(); ++i) {
        const unsigned v = r.values[i];
        const int reg = 40001 + o.start + static_cast<int>(i);
        const int idx = o.start + static_cast<int>(i);
        std::printf("%4d  %7d  0x%04X    %8u  %8.1f  %6.2f  %s\n",
                    static_cast<int>(i) + 1, reg, v, v, v / 10.0, v / 100.0,
                    (idx < 24 ? RegisterName(idx) : "超出约定 24 路"));
    }
    std::printf("----  unit=%d  FC%02d  往返 %d ms\n", o.unit, o.fc, r.rtt_ms);
}

void PrintCompact(const Options& o, const ReadResult& r)
{
    SYSTEMTIME st;
    ::GetLocalTime(&st);
    const int p1 = r.values.size() > 0 ? r.values[0] : 0;
    const int f1 = r.values.size() > 8 ? r.values[8] : 0;
    const int t1 = r.values.size() > 16 ? r.values[16] : 0;
    const int t2 = r.values.size() > 17 ? r.values[17] : 0;
    std::printf("%02d:%02d:%02d.%03d  压力1=%7.2f bar  流量1=%7.2f  温度1=%6.1f℃  温度2=%6.1f℃  (%d ms)\n",
                st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
                p1 / 100.0, f1 / 100.0, t1 / 10.0, t2 / 10.0, r.rtt_ms);
    (void)o;
}

bool WriteCsv(const std::string& path, const Options& o, const ReadResult& r)
{
    const bool exists = [] (const std::string& p) {
        FILE* f = std::fopen(p.c_str(), "rb");
        if (!f) return false;
        std::fclose(f);
        return true;
    }(path);

    FILE* f = std::fopen(path.c_str(), "ab");
    if (!f) return false;

    SYSTEMTIME st;
    ::GetLocalTime(&st);
    if (!exists) {
        std::fprintf(f, "time,seq,register,raw,div10,div100,name\n");
    }
    for (size_t i = 0; i < r.values.size(); ++i) {
        const int idx = o.start + static_cast<int>(i);
        std::fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d,%d,%d,%u,%.1f,%.2f,%s\n",
                     st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond,
                     static_cast<int>(i) + 1, 40001 + o.start + static_cast<int>(i),
                     r.values[i], r.values[i] / 10.0, r.values[i] / 100.0,
                     (idx < 24 ? RegisterName(idx) : "extra"));
    }
    std::fclose(f);
    return true;
}

bool ParseArgs(int argc, char** argv, Options& o)
{
    for (int i = 1; i < argc; ++i) {
        const std::string a = argv[i];
        auto next = [&] (std::string& dst) -> bool {
            if (i + 1 >= argc) return false;
            dst = argv[++i];
            return true;
        };
        if (a == "--ip") { if (!next(o.ip)) return false; }
        else if (a == "--port") { std::string v; if (!next(v)) return false; o.port = std::atoi(v.c_str()); }
        else if (a == "--unit") { std::string v; if (!next(v)) return false; o.unit = std::atoi(v.c_str()); }
        else if (a == "--fc") { std::string v; if (!next(v)) return false; o.fc = std::atoi(v.c_str()); }
        else if (a == "--start") { std::string v; if (!next(v)) return false; o.start = std::atoi(v.c_str()); }
        else if (a == "--count") { std::string v; if (!next(v)) return false; o.count = std::atoi(v.c_str()); }
        else if (a == "--watch") { std::string v; if (!next(v)) return false; o.watch_sec = std::atoi(v.c_str()); }
        else if (a == "--csv") { if (!next(o.csv)) return false; }
        else if (a == "--hex") { o.show_hex = true; }
        else if (a == "--help" || a == "-h") { return false; }
        else { std::printf("未知参数: %s\n", a.c_str()); return false; }
    }
    if (o.count < 1 || o.count > 125) { std::printf("--count 必须在 1~125\n"); return false; }
    if (o.fc != 3 && o.fc != 4) { std::printf("--fc 只能是 3 或 4\n"); return false; }
    return true;
}

void PrintUsage()
{
    std::printf(
        "slave20_test —— 读 Modbus TCP 从站（默认 127.0.0.1:502, unit=1, FC03, 起始 0, 24 字）\n"
        "  --ip <addr>     目标 IP，默认 127.0.0.1（同机）；跨机时填对方 IP\n"
        "  --port <n>      端口，默认 502\n"
        "  --unit <n>      从站号，默认 1\n"
        "  --fc <3|4>      功能码，默认 3（保持寄存器）\n"
        "  --start <n>     Modbus 字地址，默认 0（即 40001）\n"
        "  --count <n>     读几个字，默认 24\n"
        "  --watch <sec>   连续读多少秒，500 ms 一行\n"
        "  --csv <path>    另存明细 CSV\n"
        "  --hex           打印 TX/RX 报文\n");
}

} // namespace

int main(int argc, char** argv)
{
    ::SetConsoleOutputCP(CP_UTF8);

    Options o;
    if (!ParseArgs(argc, argv, o)) { PrintUsage(); return 2; }

    WSADATA wsa{};
    if (::WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        std::printf("WSAStartup 失败\n");
        return 2;
    }

    std::printf("==================================================\n");
    std::printf("读取 %s:%d 从站的 %d 个寄存器\n", o.ip.c_str(), o.port, o.count);
    std::printf("对应 %d~%d（压力1~8 / 流量1~8 / 温度1~8）\n",
                40001 + o.start, 40000 + o.start + o.count);
    std::printf("连接/应答超时 %d ms\n", kTimeoutMs);
    std::printf("==================================================\n");

    SOCKET s = INVALID_SOCKET;
    std::string err;
    auto tc0 = std::chrono::steady_clock::now();
    if (!Connect(s, o.ip, o.port, err)) {
        const int ms = static_cast<int>(std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::steady_clock::now() - tc0).count());
        std::printf("连接：失败（%d ms）—— %s\n", ms, err.c_str());
        std::printf("提示：确认从站 APP 已启动并监听 127.0.0.1:502；跨机时用 --ip <对方IP>\n");
        ::WSACleanup();
        return 1;
    }
    std::printf("连接：成功（%d ms）\n",
                static_cast<int>(std::chrono::duration_cast<std::chrono::milliseconds>(
                    std::chrono::steady_clock::now() - tc0).count()));

    if (o.watch_sec > 0) {
        std::printf("\n连续读取 %d 秒（Ctrl+C 结束）：\n", o.watch_sec);
        const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(o.watch_sec);
        while (std::chrono::steady_clock::now() < end) {
            ReadResult r = ReadRegisters(s, o);
            if (!r.ok) {
                std::printf("读取失败：%s\n", r.error.c_str());
            } else {
                PrintCompact(o, r);
                if (!o.csv.empty()) WriteCsv(o.csv, o, r);
            }
            ::Sleep(500);
        }
    } else {
        ReadResult r = ReadRegisters(s, o);
        if (o.show_hex || !r.ok) {
            std::printf("TX: %s\n", r.tx_hex.c_str());
            if (!r.rx_hex.empty()) std::printf("RX: %s\n", r.rx_hex.c_str());
        }
        if (!r.ok) {
            std::printf("读取失败：%s\n", r.error.c_str());
            ::closesocket(s);
            ::WSACleanup();
            return 1;
        }
        PrintTable(o, r);
        if (!o.csv.empty() && WriteCsv(o.csv, o, r)) {
            std::printf("明细 CSV: %s\n", o.csv.c_str());
        }
    }

    ::closesocket(s);
    ::WSACleanup();
    return 0;
}
