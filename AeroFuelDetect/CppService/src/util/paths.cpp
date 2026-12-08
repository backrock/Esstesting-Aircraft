#include "util/paths.h"

#include <windows.h>
#include <cstdio>

#include "util/fileio.h"

namespace util {

std::string ToUtf8(const std::wstring& w) {
    if (w.empty()) return std::string();
    const int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()),
                                      nullptr, 0, nullptr, nullptr);
    std::string s(static_cast<size_t>(n > 0 ? n : 0), '\0');
    if (n > 0) WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()),
                                   &s[0], n, nullptr, nullptr);
    return s;
}

std::wstring ToWide(const std::string& s) {
    if (s.empty()) return std::wstring();
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n > 0 ? n : 0), L'\0');
    if (n > 0) MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), &w[0], n);
    return w;
}

std::string ModuleDir() {
    wchar_t buf[MAX_PATH] = {0};
    HMODULE mod = GetModuleHandleW(L"CommonLib.dll");
    if (!mod) mod = GetModuleHandleW(nullptr);
    GetModuleFileNameW(mod, buf, MAX_PATH);
    const std::string path = ToUtf8(buf);
    const size_t slash = path.find_last_of("\\/");
    return slash == std::string::npos ? std::string(".") : path.substr(0, slash);
}

bool IsRelativePath(const std::string& p) {
    if (p.empty()) return true;
    if (p.size() > 1 && (p[1] == ':')) return false;      // "D:\..."
    if (p.rfind("\\\\", 0) == 0) return false;            // UNC
    return p[0] != '\\' && p[0] != '/';
}

std::string JoinPath(const std::string& a, const std::string& b) {
    if (a.empty()) return b;
    if (b.empty()) return a;
    const char last = a.back();
    if (last == '\\' || last == '/') return a + b;
    return a + "\\" + b;
}

std::string ParentDirOf(const std::string& path) {
    const size_t slash = path.find_last_of("\\/");
    return slash == std::string::npos ? std::string(".") : path.substr(0, slash);
}

std::string EngineConfigDir() { return JoinPath(ModuleDir(), "Engine\\config"); }
std::string EngineLogDir()    { return JoinPath(ModuleDir(), "Engine\\logs"); }
std::string EngineDataDir()   { return JoinPath(ModuleDir(), "Engine\\data"); }

// 2026-12-08：日志也按模块分目录。串口/Modbus 各自写自己的 logs，
// 引擎那份同时汇总裁（见 Logger::SetMirror），UI 面板内容不受影响。
std::string SerialLogDir()    { return JoinPath(ModuleDir(), "Serial\\logs"); }
std::string ModbusLogDir()    { return JoinPath(ModuleDir(), "Modbus\\logs"); }
std::string SerialConfigDir() { return JoinPath(ModuleDir(), "Serial\\config"); }
std::string ModbusConfigDir() { return JoinPath(ModuleDir(), "Modbus\\config"); }

std::string ReadTextUtf8(const std::string& path, bool& ok) {
    ok = false;
    FILE* fp = FopenUtf8(path, "rb");
    if (!fp) return std::string();
    std::string text;
    char buf[4096];
    size_t n = 0;
    while ((n = std::fread(buf, 1, sizeof(buf), fp)) > 0) text.append(buf, n);
    std::fclose(fp);
    ok = true;
    return text;
}

} // namespace util
