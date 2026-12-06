#include "inifile.h"
#include <windows.h>
#include <cstdio>
#include <cstdlib>
#include <cerrno>
#include <cctype>
#include <vector>
#include "fileio.h"
#include "paths.h"

namespace util {
namespace {

std::string ToUtf8(const std::string& bytes) {
    if (bytes.empty()) return std::string();
    // Try GBK (code page 936) first - that is what the bench machine writes.
    int n = MultiByteToWideChar(936, 0, bytes.c_str(), static_cast<int>(bytes.size()), nullptr, 0);
    if (n <= 0) {
        n = MultiByteToWideChar(CP_ACP, 0, bytes.c_str(), static_cast<int>(bytes.size()), nullptr, 0);
    }
    if (n <= 0) return bytes;
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(936, 0, bytes.c_str(), static_cast<int>(bytes.size()), &w[0], n);
    const int m = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), n, nullptr, 0, nullptr, nullptr);
    std::string s(static_cast<size_t>(m > 0 ? m : 0), '\0');
    if (m > 0) WideCharToMultiByte(CP_UTF8, 0, w.c_str(), n, &s[0], m, nullptr, nullptr);
    return s;
}

std::string Trim(const std::string& s) {
    size_t a = 0, b = s.size();
    while (a < b && std::isspace(static_cast<unsigned char>(s[a]))) ++a;
    while (b > a && std::isspace(static_cast<unsigned char>(s[b - 1]))) --b;
    return s.substr(a, b - a);
}

std::string ToGbk(const std::string& utf8) {
    if (utf8.empty()) return std::string();
    const int n = MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), static_cast<int>(utf8.size()), nullptr, 0);
    if (n <= 0) return utf8;
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), static_cast<int>(utf8.size()), &w[0], n);
    const int m = WideCharToMultiByte(936, 0, w.c_str(), n, nullptr, 0, nullptr, nullptr);
    if (m <= 0) return utf8;
    std::string s(static_cast<size_t>(m), '\0');
    WideCharToMultiByte(936, 0, w.c_str(), n, &s[0], m, nullptr, nullptr);
    return s;
}

} // namespace

bool LoadIni(const std::string& path, std::map<std::string, std::string>& out, std::string* err) {
    FILE* fp = FopenUtf8(path, "rb");
    if (!fp) {
        // 文件在、但打不开 = 被别的程序锁住（Excel / 记事本 / 还留着旧进程），
        // 和"文件不存在"要分开报，否则现场根本查不出原因。
        if (err) {
            *err = FileExistsUtf8(path)
                       ? "ini read failed (locked by another program? errno=" + std::to_string(errno) + "): " + path
                       : "ini not found: " + path;
        }
        return false;
    }
    std::string raw;
    std::vector<char> buf(4096);
    size_t n = 0;
    while ((n = std::fread(buf.data(), 1, buf.size(), fp)) > 0) raw.append(buf.data(), n);
    std::fclose(fp);

    const std::string text = ToUtf8(raw);
    std::string section;
    size_t pos = 0;
    while (pos <= text.size()) {
        const size_t end = text.find('\n', pos);
        std::string line = Trim(text.substr(pos, end == std::string::npos ? std::string::npos : end - pos));
        pos = (end == std::string::npos) ? text.size() + 1 : end + 1;

        if (line.empty() || line[0] == ';' || line[0] == '#') continue;
        if (line.front() == '[' && line.back() == ']') {
            section = Trim(line.substr(1, line.size() - 2));
            continue;
        }
        const size_t eq = line.find('=');
        if (eq == std::string::npos) continue;
        const std::string key = Trim(line.substr(0, eq));
        const std::string val = Trim(line.substr(eq + 1));
        if (key.empty()) continue;
        // The bench file repeats BTextBox1..8 across several blocks. Windows'
        // GetPrivateProfileString returns the FIRST hit and the old reader used
        // exactly that API, so the first occurrence must win (verified against
        // IniSetting.ini: BTextBox2 reads 10.128, not aircraft001).
        if (out.find(key) == out.end()) out[key] = val;
    }
    return true;
}

int IniInt(const std::map<std::string, std::string>& ini, const std::string& key, int def) {
    const std::string v = IniString(ini, key, "");
    if (v.empty()) return def;
    char* end = nullptr;
    const long parsed = std::strtol(v.c_str(), &end, 10);
    if (end == v.c_str()) return def;
    return static_cast<int>(parsed);
}

double IniDouble(const std::map<std::string, std::string>& ini, const std::string& key, double def) {
    const std::string v = IniString(ini, key, "");
    if (v.empty()) return def;
    char* end = nullptr;
    const double parsed = std::strtod(v.c_str(), &end);
    if (end == v.c_str()) return def;
    return parsed;
}

std::string IniString(const std::map<std::string, std::string>& ini, const std::string& key,
                      const std::string& def) {
    const auto it = ini.find(key);
    return it == ini.end() ? def : it->second;
}

bool SaveIniValues(const std::string& path,
                   const std::vector<std::pair<std::string, std::string>>& kvs,
                   std::string* err) {
    if (kvs.empty()) return true;

    FILE* fp = FopenUtf8(path, "rb");
    if (!fp) {
        // 文件在、但打不开 = 被别的程序锁住（Excel / 记事本 / 还留着旧进程），
        // 和"文件不存在"要分开报，否则现场根本查不出原因。
        if (err) {
            *err = FileExistsUtf8(path)
                       ? "ini read failed (locked by another program? errno=" + std::to_string(errno) + "): " + path
                       : "ini not found: " + path;
        }
        return false;
    }
    std::string raw;
    std::vector<char> buf(4096);
    size_t n = 0;
    while ((n = std::fread(buf.data(), 1, buf.size(), fp)) > 0) raw.append(buf.data(), n);
    std::fclose(fp);

    const std::string text = ToUtf8(raw);

    // Keep the file's own line layout: only the value text of the target keys changes.
    std::vector<std::string> lines;
    {
        size_t pos = 0;
        while (pos <= text.size()) {
            const size_t end = text.find('\n', pos);
            std::string line = text.substr(pos, end == std::string::npos ? std::string::npos : end - pos);
            if (!line.empty() && line.back() == '\r') line.pop_back();
            lines.push_back(line);
            pos = (end == std::string::npos) ? text.size() + 1 : end + 1;
        }
        if (!lines.empty() && lines.back().empty()) lines.pop_back();   // trailing newline
    }

    std::vector<bool> done(kvs.size(), false);
    bool inParam = false;
    bool paramFound = false;
    size_t paramInsertAt = std::string::npos;

    for (size_t i = 0; i < lines.size(); ++i) {
        const std::string t = Trim(lines[i]);
        if (!t.empty() && t.front() == '[') {
            if (inParam) paramInsertAt = i;             // end of the [Parameter] block
            inParam = (t.size() >= 2 && t.back() == ']' && Trim(t.substr(1, t.size() - 2)) == "Parameter");
            if (inParam) paramFound = true;
            continue;
        }
        if (!inParam) continue;
        const size_t eq = t.find('=');
        if (eq == std::string::npos) continue;
        const std::string key = Trim(t.substr(0, eq));
        for (size_t k = 0; k < kvs.size(); ++k) {
            if (done[k] || key != kvs[k].first) continue;
            lines[i] = kvs[k].first + "=" + kvs[k].second;
            done[k] = true;
        }
    }
    if (inParam) paramInsertAt = lines.size();

    // Keys that do not exist yet go to the end of [Parameter] (or a new block).
    std::vector<std::string> extra;
    for (size_t k = 0; k < kvs.size(); ++k) {
        if (!done[k]) extra.push_back(kvs[k].first + "=" + kvs[k].second);
    }
    if (!extra.empty()) {
        if (!paramFound) {
            lines.push_back("[Parameter]");
            paramInsertAt = lines.size();
        }
        lines.insert(lines.begin() + static_cast<std::ptrdiff_t>(paramInsertAt),
                     extra.begin(), extra.end());
    }

    std::string out;
    out.reserve(text.size() + 64);
    for (const auto& line : lines) {
        out += line;
        out += "\r\n";
    }

    // 2026-12-06：改成"写临时文件 → 刷盘 → 原子替换"，并把每一步的返回值都看住。
    //   原来直接 "wb" 覆盖原文件，而且 fwrite/fclose 的返回值没人检查：磁盘满、
    //   目录只读、文件被 Excel/记事本锁住时函数照样返回 true，界面显示"已保存"，
    //   文件其实是空的或写了一半，下次启动读到的就是坏配置。
    const std::string gbk = ToGbk(out);
    const std::string tmpPath = path + ".tmp";
    fp = FopenUtf8(tmpPath, "wb");
    if (!fp) {
        if (err) *err = "ini not writable (tmp open failed, errno=" + std::to_string(errno) + "): " + path;
        return false;
    }
    const size_t wrote = std::fwrite(gbk.data(), 1, gbk.size(), fp);
    if (wrote != gbk.size()) {
        if (err) *err = "ini write incomplete (" + std::to_string(wrote) + "/" + std::to_string(gbk.size()) +
                        " bytes, errno=" + std::to_string(errno) + "), disk full or quota: " + path;
        std::fclose(fp);
        RemoveUtf8(tmpPath);
        return false;
    }
    if (std::fflush(fp) != 0) {
        if (err) *err = "ini flush failed (errno=" + std::to_string(errno) + "): " + path;
        std::fclose(fp);
        RemoveUtf8(tmpPath);
        return false;
    }
    if (std::fclose(fp) != 0) {
        if (err) *err = "ini close failed (errno=" + std::to_string(errno) + "): " + path;
        RemoveUtf8(tmpPath);
        return false;
    }
    // 替换是原子的：要么整份新文件生效，要么还是原来那份，不会出现半截 ini。
    if (!MoveFileExW(ToWide(tmpPath).c_str(), ToWide(path).c_str(),
                     MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
        const DWORD e = GetLastError();
        if (err) *err = "ini replace failed (win32=" + std::to_string(static_cast<unsigned long>(e)) + "): " + path;
        RemoveUtf8(tmpPath);
        return false;
    }
    return true;
}

} // namespace util
