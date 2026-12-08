#include "serial_port.h"
#include <windows.h>
#include <vector>
#include <sstream>
#include "util/logger.h"

namespace platform {

static std::string winErr(DWORD code) {
    char buf[256] = {0};
    const DWORD n = FormatMessageA(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
                                   nullptr, code, 0, buf, sizeof(buf) - 1, nullptr);
    std::ostringstream os;
    os << "err=" << code;
    if (n) {
        // FormatMessageA returns ANSI (GBK on the bench machine); the log is UTF-8.
        const int w = MultiByteToWideChar(CP_ACP, 0, buf, static_cast<int>(n), nullptr, 0);
        std::wstring wide(static_cast<size_t>(w > 0 ? w : 0), L'\0');
        if (w > 0) MultiByteToWideChar(CP_ACP, 0, buf, static_cast<int>(n), &wide[0], w);
        const int u = WideCharToMultiByte(CP_UTF8, 0, wide.c_str(), static_cast<int>(wide.size()),
                                          nullptr, 0, nullptr, nullptr);
        std::string s(static_cast<size_t>(u > 0 ? u : 0), '\0');
        if (u > 0) WideCharToMultiByte(CP_UTF8, 0, wide.c_str(), static_cast<int>(wide.size()),
                                       &s[0], u, nullptr, nullptr);
        while (!s.empty() && (s.back() == '\r' || s.back() == '\n' || s.back() == ' ')) s.pop_back();
        if (!s.empty()) os << " (" << s << ")";
    }
    return os.str();
}

std::string SerialPort::Describe(const SerialConfig& cfg) {
    std::ostringstream os;
    os << cfg.port << " " << cfg.baud << "," << cfg.dataBits << cfg.parity << cfg.stopBits
       << " tmo=" << cfg.readTimeoutMs << "ms";
    return os.str();
}

SerialPort::~SerialPort() { Close(); }

bool SerialPort::Open(const SerialConfig& cfg, std::string& err) {
    Close();
    cfg_ = cfg;
    std::string path = "\\\\.\\" + cfg.port;
    handle_ = CreateFileA(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                          OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (handle_ == INVALID_HANDLE_VALUE) {
        const DWORD e = GetLastError();
        handle_ = nullptr;
        err = "open " + cfg.port + " failed: " + winErr(e);
        return false;
    }

    DCB dcb{};
    dcb.DCBlength = sizeof(DCB);
    if (!GetCommState(static_cast<HANDLE>(handle_), &dcb)) {
        err = "GetCommState failed: " + winErr(GetLastError());
        Close();
        return false;
    }
    dcb.BaudRate = static_cast<DWORD>(cfg.baud);
    dcb.ByteSize = static_cast<BYTE>(cfg.dataBits);
    dcb.StopBits = (cfg.stopBits >= 2) ? TWOSTOPBITS : ONESTOPBIT;
    dcb.Parity = (cfg.parity == 'E') ? EVENPARITY : (cfg.parity == 'O') ? ODDPARITY : NOPARITY;
    dcb.fBinary = TRUE;
    dcb.fParity = (cfg.parity != 'N') ? TRUE : FALSE;
    dcb.fOutxCtsFlow = cfg.rtsCts ? TRUE : FALSE;
    dcb.fRtsControl = cfg.rtsCts ? RTS_CONTROL_HANDSHAKE : RTS_CONTROL_ENABLE;
    dcb.fOutxDsrFlow = cfg.dtrDsr ? TRUE : FALSE;
    dcb.fDtrControl = cfg.dtrDsr ? DTR_CONTROL_HANDSHAKE : DTR_CONTROL_ENABLE;
    dcb.fDsrSensitivity = FALSE;
    dcb.fOutX = FALSE;
    dcb.fInX = FALSE;
    dcb.fNull = FALSE;
    dcb.fAbortOnError = FALSE;
    if (!SetCommState(static_cast<HANDLE>(handle_), &dcb)) {
        err = "SetCommState failed: " + winErr(GetLastError());
        Close();
        return false;
    }

    COMMTIMEOUTS tmo{};
    // Return as soon as >=1 byte arrived, then let ReadExact() loop to its deadline.
    tmo.ReadIntervalTimeout = 20;
    tmo.ReadTotalTimeoutMultiplier = 0;
    tmo.ReadTotalTimeoutConstant = 60;
    tmo.WriteTotalTimeoutMultiplier = 0;
    tmo.WriteTotalTimeoutConstant = static_cast<DWORD>(cfg.writeTimeoutMs);
    if (!SetCommTimeouts(static_cast<HANDLE>(handle_), &tmo)) {
        err = "SetCommTimeouts failed: " + winErr(GetLastError());
        Close();
        return false;
    }

    PurgeComm(static_cast<HANDLE>(handle_), PURGE_RXCLEAR | PURGE_TXCLEAR | PURGE_RXABORT | PURGE_TXABORT);
    util::Logger::SerialLog().Info("serial open ok: " + Describe(cfg));
    return true;
}

void SerialPort::Close() {
    if (handle_) {
        CloseHandle(static_cast<HANDLE>(handle_));
        handle_ = nullptr;
    }
}

bool SerialPort::Write(const std::string& bytes, std::string& err) {
    if (!handle_) { err = "port not open"; return false; }
    DWORD written = 0;
    if (!WriteFile(static_cast<HANDLE>(handle_), bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr)) {
        err = "WriteFile failed: " + winErr(GetLastError());
        return false;
    }
    if (written != bytes.size()) {
        err = "WriteFile partial write";
        return false;
    }
    return true;
}

bool SerialPort::ReadExact(size_t n, std::string& out, std::string& err) {
    out.clear();
    if (!handle_) { err = "port not open"; return false; }
    const DWORD start = GetTickCount();
    const DWORD deadline = start + static_cast<DWORD>(cfg_.readTimeoutMs);
    while (out.size() < n) {
        char buf[512];
        const DWORD want = static_cast<DWORD>(std::min<size_t>(sizeof(buf), n - out.size()));
        DWORD got = 0;
        if (!ReadFile(static_cast<HANDLE>(handle_), buf, want, &got, nullptr)) {
            const DWORD e = GetLastError();
            if (e == ERROR_OPERATION_ABORTED) { err = "read aborted"; return false; }
            err = "ReadFile failed: " + winErr(e);
            return false;
        }
        if (got > 0) out.append(buf, got);
        if (out.size() >= n) break;
        if (GetTickCount() > deadline) {
            err = "read timeout";
            return false;
        }
    }
    return out.size() == n;
}

bool SerialPort::ReadIdle(std::string& out, int idleMs, int totalMs, std::string& err) {
    out.clear();
    if (!handle_) { err = "port not open"; return false; }
    if (idleMs < 20) idleMs = 20;
    if (totalMs < idleMs) totalMs = idleMs;
    const DWORD start = GetTickCount();
    DWORD lastByte = start;
    while (true) {
        char buf[512];
        DWORD got = 0;
        if (!ReadFile(static_cast<HANDLE>(handle_), buf, sizeof(buf), &got, nullptr)) {
            const DWORD e = GetLastError();
            if (e == ERROR_OPERATION_ABORTED) { err = "read aborted"; return false; }
            err = "ReadFile failed: " + winErr(e);
            return false;
        }
        const DWORD now = GetTickCount();
        if (got > 0) {
            out.append(buf, got);
            lastByte = now;
            continue;                      // keep draining while bytes are coming
        }
        if (!out.empty() && (now - lastByte) >= static_cast<DWORD>(idleMs)) break;
        if ((now - start) >= static_cast<DWORD>(totalMs)) {
            if (out.empty()) { err = "read timeout (no data)"; return false; }
            break;
        }
    }
    err.clear();
    return true;
}

void SerialPort::FlushInput() {
    if (handle_) PurgeComm(static_cast<HANDLE>(handle_), PURGE_RXCLEAR);
}

std::string EnumeratePorts() {
    std::ostringstream os;
    for (int i = 1; i <= 256; ++i) {
        const std::string name = "COM" + std::to_string(i);
        const std::string path = "\\\\.\\" + name;
        HANDLE h = CreateFileA(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                               OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h != INVALID_HANDLE_VALUE) {
            CloseHandle(h);
            if (os.tellp() > 0) os << ";";
            os << name;
        }
    }
    const std::string s = os.str();
    return s.empty() ? "<none>" : s;
}

} // namespace platform
