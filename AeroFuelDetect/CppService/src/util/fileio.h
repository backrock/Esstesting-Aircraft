#pragma once
// ============================================================================
// UTF-8 路径文件读写封装
// ----------------------------------------------------------------------------
// 工程目录含中文（D:\esstesting\燃油检测\...），MSVC 窄字符 CRT 的 fopen
// 遇到非 ASCII 路径会直接失败，所以全工程的文件操作都必须走这里：
// 先 MultiByteToWideChar 转 UTF-16，再交给 _wfopen。
// 直接调用 fopen/std::ofstream 在本工程里视为错误用法。
// ============================================================================
// fopen() wrapper that accepts a UTF-8 path.
// The MSVC narrow CRT cannot open paths containing non-ASCII characters, and this
// project lives under "D:\...\燃油检测\...", so every file open goes through here.
// Same reason for the helpers below: std::filesystem::path is built from a *narrow*
// string using the ANSI code page, so it quietly fails on the Chinese directory and
// reports "0 files" / size -1. Everything that stats or lists files uses these.
#include <cstdio>
#include <string>
#include <vector>

namespace util {

// 打开文件；mode 与 fopen 一致（"rb"/"wb"/"ab"…）。失败返回 nullptr。
FILE* FopenUtf8(const std::string& path, const char* mode);
// 删除文件（文件不存在也返回 true，语义等同于"确保不存在"）。
bool RemoveUtf8(const std::string& path);
// Creates the directory (and any missing parent) for a UTF-8 path.
bool EnsureDirUtf8(const std::string& dir);

// Size in bytes, -1 when the file does not exist.
long long FileSizeUtf8(const std::string& path);
bool FileExistsUtf8(const std::string& path);
bool DirExistsUtf8(const std::string& path);
// Full paths of the regular files directly inside dir (empty when missing).
std::vector<std::string> ListDirUtf8(const std::string& dir);

} // namespace util
