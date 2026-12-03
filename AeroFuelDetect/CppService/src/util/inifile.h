#pragma once
// Reader for the original bench file IniSetting.ini ([Parameter] key=value).
// The real file from the machine is GBK encoded, so the bytes are converted to
// UTF-8 before the keys are parsed; keys and numbers are plain ASCII anyway.
#include <map>
#include <string>
#include <utility>
#include <vector>

namespace util {

bool LoadIni(const std::string& path, std::map<std::string, std::string>& out, std::string* err);

// Rewrites the listed keys inside [Parameter] and saves the file back in place,
// GBK encoded like the bench machine wrote it. Only the FIRST occurrence of a key
// is replaced - that is the one LoadIni returns. Keys that are absent are appended
// at the end of the [Parameter] block. Other sections, comments and key order are
// left untouched (old Form1C BAOCHUN3 behaved the same way).
bool SaveIniValues(const std::string& path,
                   const std::vector<std::pair<std::string, std::string>>& kvs,
                   std::string* err);

// Missing keys fall back to the default; empty or unparsable values do the same.
int IniInt(const std::map<std::string, std::string>& ini, const std::string& key, int def);
double IniDouble(const std::map<std::string, std::string>& ini, const std::string& key, double def);
std::string IniString(const std::map<std::string, std::string>& ini, const std::string& key,
                      const std::string& def = "");

} // namespace util
