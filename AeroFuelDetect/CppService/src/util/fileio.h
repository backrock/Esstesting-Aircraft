#pragma once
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

FILE* FopenUtf8(const std::string& path, const char* mode);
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
