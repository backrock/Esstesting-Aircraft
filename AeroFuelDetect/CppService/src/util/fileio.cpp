#include "fileio.h"
#include <windows.h>

namespace util {

static std::wstring ToWide(const std::string& utf8) {
    if (utf8.empty()) return std::wstring();
    const int n = MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), -1, nullptr, 0);
    if (n <= 0) return std::wstring();
    std::wstring wide(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), -1, &wide[0], n);
    wide.resize(static_cast<size_t>(n - 1));
    return wide;
}

FILE* FopenUtf8(const std::string& path, const char* mode) {
    if (path.empty() || !mode) return nullptr;
    return _wfopen(ToWide(path).c_str(), ToWide(mode).c_str());
}

bool RemoveUtf8(const std::string& path) {
    if (path.empty()) return false;
    return DeleteFileW(ToWide(path).c_str()) != 0;
}

bool EnsureDirUtf8(const std::string& dir) {
    if (dir.empty()) return false;
    const std::wstring wide = ToWide(dir);
    if (wide.empty()) return false;

    // Walk the path segment by segment so nested "D:\a\b\c" works.
    std::wstring partial;
    partial.reserve(wide.size());
    for (size_t i = 0; i < wide.size(); ++i) {
        const wchar_t c = wide[i];
        partial.push_back(c);
        const bool last = (i + 1 == wide.size());
        if (c == L'\\' || c == L'/' || last) {
            if (partial.size() <= 1) continue;                 // "\"
            if (partial.size() == 3 && partial[1] == L':') continue; // "D:\"
            CreateDirectoryW(partial.c_str(), nullptr);
        }
    }
    DWORD attr = GetFileAttributesW(wide.c_str());
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY);
}

static bool StatsUtf8(const std::string& path, WIN32_FILE_ATTRIBUTE_DATA& out) {
    if (path.empty()) return false;
    const std::wstring wide = ToWide(path);
    if (wide.empty()) return false;
    return GetFileAttributesExW(wide.c_str(), GetFileExInfoStandard, &out) != 0;
}

long long FileSizeUtf8(const std::string& path) {
    WIN32_FILE_ATTRIBUTE_DATA d;
    if (!StatsUtf8(path, d)) return -1;
    if (d.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) return -1;
    return (static_cast<long long>(d.nFileSizeHigh) << 32) | static_cast<long long>(d.nFileSizeLow);
}

bool FileExistsUtf8(const std::string& path) {
    WIN32_FILE_ATTRIBUTE_DATA d;
    if (!StatsUtf8(path, d)) return false;
    return (d.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

bool DirExistsUtf8(const std::string& path) {
    WIN32_FILE_ATTRIBUTE_DATA d;
    if (!StatsUtf8(path, d)) return false;
    return (d.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

std::vector<std::string> ListDirUtf8(const std::string& dir) {
    std::vector<std::string> out;
    if (dir.empty()) return out;
    std::wstring pattern = ToWide(dir);
    if (pattern.empty()) return out;
    if (pattern.back() != L'\\' && pattern.back() != L'/') pattern.push_back(L'\\');
    pattern.push_back(L'*');

    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW(pattern.c_str(), &fd);
    if (h == INVALID_HANDLE_VALUE) return out;
    std::wstring base = ToWide(dir);
    if (base.empty()) { FindClose(h); return out; }
    if (base.back() != L'\\' && base.back() != L'/') base.push_back(L'\\');
    do {
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
        std::wstring full = base + fd.cFileName;
        const int n = WideCharToMultiByte(CP_UTF8, 0, full.c_str(), -1, nullptr, 0, nullptr, nullptr);
        if (n <= 0) continue;
        std::string utf8(static_cast<size_t>(n), '\0');
        WideCharToMultiByte(CP_UTF8, 0, full.c_str(), -1, &utf8[0], n, nullptr, nullptr);
        utf8.resize(static_cast<size_t>(n - 1));
        out.push_back(utf8);
    } while (FindNextFileW(h, &fd));
    FindClose(h);
    return out;
}

} // namespace util
