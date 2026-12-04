#include "report/report_build.h"
#include <windows.h>
#include <ctime>
#include <string>
#include <vector>

namespace report {
namespace {
std::string TimeTag() {
    std::time_t t = std::time(nullptr); std::tm tmv{}; localtime_s(&tmv, &t);
    char buf[32]{}; std::strftime(buf, sizeof(buf), "%Y%m%d_%H%M%S", &tmv); return buf;
}
std::string Narrow(const wchar_t* text) {
    if (!text) return {};
    const int n = WideCharToMultiByte(CP_UTF8, 0, text, -1, nullptr, 0, nullptr, nullptr);
    if (n <= 1) return {};
    std::string s(static_cast<size_t>(n - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text, -1, &s[0], n, nullptr, nullptr); return s;
}
bool Exists(const std::string& utf8) {
    const std::wstring w = Widen(utf8); if (w.empty()) return false;
    const DWORD a = GetFileAttributesW(w.c_str());
    return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY) == 0;
}
bool DirExists(const std::string& utf8) {
    const std::wstring w = Widen(utf8); if (w.empty()) return false;
    const DWORD a = GetFileAttributesW(w.c_str());
    return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY) != 0;
}
unsigned long long FileTime64(const FILETIME& ft) {
    return (static_cast<unsigned long long>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime;
}
}

std::wstring Widen(const std::string& text) {
    const int n = MultiByteToWideChar(CP_UTF8, 0, text.c_str(), -1, nullptr, 0);
    if (n <= 1) return {};
    std::wstring w(static_cast<size_t>(n - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, text.c_str(), -1, &w[0], n); return w;
}

int SpawnHidden(const std::wstring& cmdline) {
    std::vector<wchar_t> buf(cmdline.begin(), cmdline.end()); buf.push_back(L'\0');
    STARTUPINFOW si{}; si.dwFlags = STARTF_USESHOWWINDOW; si.wShowWindow = SW_HIDE;
    PROCESS_INFORMATION pi{};
    if (!CreateProcessW(nullptr, buf.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) return -1;
    const DWORD wait = WaitForSingleObject(pi.hProcess, 300000);
    if (wait == WAIT_TIMEOUT) {
        TerminateProcess(pi.hProcess, 124);
        WaitForSingleObject(pi.hProcess, 5000);
        CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
        return 124;
    }
    if (wait != WAIT_OBJECT_0) {
        CloseHandle(pi.hProcess); CloseHandle(pi.hThread); return 125;
    }
    DWORD code = 1;
    const BOOL gotCode = GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
    return gotCode ? static_cast<int>(code) : 126;
}

std::string NewestRptCsv(const std::string& dir) {
    WIN32_FIND_DATAW fd{}; const std::wstring pattern = Widen(dir + "\\rpt_*.csv");
    if (pattern.empty()) return {};
    HANDLE h = FindFirstFileW(pattern.c_str(), &fd); if (h == INVALID_HANDLE_VALUE) return {};
    std::string newest; unsigned long long newestTime = 0;
    do {
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
        const std::string name = Narrow(fd.cFileName);
        if (name.rfind("rpt_", 0) != 0 || name.size() < 4 || name.compare(name.size() - 4, 4, ".csv") != 0) continue;
        const auto t = FileTime64(fd.ftLastWriteTime);
        if (t > newestTime) { newestTime = t; newest = dir + "\\" + name; }
    } while (FindNextFileW(h, &fd));
    FindClose(h); return newest;
}
std::string DefaultTemplate(const std::string& baseDir) {
    const std::string a = baseDir + "\\config\\检测报告.xlsx";
    return Exists(a) ? a : baseDir + "\\检测报告.xlsx";
}

int BuildAutoReport(const std::string& baseDir, const std::string& flowId,
                    const std::string& csv, const std::string& sampleNo,
                    int seconds, bool aborted, std::string& writtenPath, std::string& err) {
    writtenPath.clear();
    if (csv.empty() || !Exists(csv)) { err = "no data csv for " + flowId; return 2; }
    struct Choice { const char* tpl; const char* script; const char* outDir; };
    Choice c{"检测报告.xlsx", "make_report.ps1", "RYREPT2"};
    if (flowId == "TEMP_CAL") c = {"RYTestReport1.xlsx", "make_report_sub.ps1", "RYREPT1"};
    else if (flowId == "HEATFLUX_CAL") c = {"RYTestReport2.xlsx", "make_report_sub.ps1", "RYREPT2"};
    else if (flowId == "HEAT_CAL") c = {"RYTestReport3.xlsx", "make_report_sub.ps1", "RYREPT3"};
    else if (flowId == "SAMPLE_TEST") c = {"RYTestReport4.xlsx", "make_report_sub.ps1", "RYREPT4"};
    else if (flowId != "MAIN") { err = "no report template for flow " + flowId; return 2; }

    std::string tpl = baseDir + "\\config\\" + c.tpl;
    if (!Exists(tpl)) tpl = baseDir + "\\Assets\\Legacy\\" + c.tpl;
    if (!Exists(tpl)) tpl = baseDir + "\\" + c.tpl;
    if (!Exists(tpl)) { err = std::string("template not found: ") + c.tpl; return 2; }
    const std::string script = baseDir + "\\config\\" + c.script;
    if (!Exists(script)) { err = "script not found: " + script; return 2; }
    const std::string outDir = baseDir + "\\" + c.outDir;
    if (!DirExists(outDir) && !CreateDirectoryW(Widen(outDir).c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS) {
        err = "cannot create output directory: " + outDir; return 2;
    }
    // Millisecond suffix avoids overwriting reports created in the same second.
    SYSTEMTIME now{}; GetLocalTime(&now);
    char suffix[40]{}; std::snprintf(suffix, sizeof(suffix), "%s_%03u", TimeTag().c_str(), now.wMilliseconds);
    const std::string out = outDir + "\\" + suffix + (aborted ? "_ABORT" : "") + ".xlsx";
    std::string body;
    if (std::string(c.script) == "make_report.ps1") {
        body = " -NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" -Csv \"" + csv +
               "\" -Out \"" + out + "\" -Template \"" + tpl + "\" -IniPath \"" + baseDir + "\\config\\IniSetting.ini\"";
    } else {
        body = " -NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" -Csv \"" + csv +
               "\" -Out \"" + out + "\" -Template \"" + tpl + "\" -SampleNo \"" + sampleNo +
               "\" -Seconds " + std::to_string(seconds < 0 ? 0 : seconds);
    }
    int rc = SpawnHidden(L"pwsh.exe" + Widen(body));
    if (rc == -1) rc = SpawnHidden(L"powershell.exe" + Widen(body));
    if (rc == -1) { err = "cannot start PowerShell (pwsh.exe / powershell.exe)"; return 3; }
    if (rc != 0) { err = "report script failed or timed out, rc=" + std::to_string(rc); return 4; }
    if (!Exists(out)) { err = "script returned 0 but no file: " + out; return 4; }
    writtenPath = out; return 0;
}

int BuildExcel(const std::string& baseDir, const std::string& csvIn, const std::string& outIn,
               const std::string& tplIn, std::string& writtenPath, std::string& err) {
    writtenPath.clear();
    std::string csv = csvIn;
    if (csv.empty()) csv = NewestRptCsv(baseDir + "\\data");
    if (csv.empty() || !Exists(csv)) { err = "no report csv found (run the test first)"; return 2; }
    const std::string tpl = tplIn.empty() ? DefaultTemplate(baseDir) : tplIn;
    if (!Exists(tpl)) { err = "template not found: " + tpl; return 2; }
    const std::string script = baseDir + "\\config\\make_report.ps1";
    if (!Exists(script)) { err = "script not found: " + script; return 2; }
    const std::string ini = baseDir + "\\config\\IniSetting.ini";
    const std::string outDir = baseDir + "\\RYREPT2";
    if (!DirExists(outDir)) CreateDirectoryW(Widen(outDir).c_str(), nullptr);
    const std::string out = outIn.empty() ? (outDir + "\\" + TimeTag() + ".xlsx") : outIn;
    const std::string body = " -NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" -Csv \"" + csv +
        "\" -Out \"" + out + "\" -Template \"" + tpl + "\" -IniPath \"" + ini + "\"";
    int rc = SpawnHidden(L"pwsh.exe" + Widen(body));
    if (rc == -1) rc = SpawnHidden(L"powershell.exe" + Widen(body));
    if (rc == -1) { err = "cannot start PowerShell (pwsh.exe / powershell.exe)"; return 3; }
    if (rc != 0) { err = "report script failed or timed out, rc=" + std::to_string(rc); return 4; }
    if (!Exists(out)) { err = "script returned 0 but no file: " + out; return 4; }
    writtenPath = out; return 0;
}
} // namespace report
