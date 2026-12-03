#include "csv_writer.h"
#include <chrono>
#include <ctime>
#include <filesystem>
#include <sstream>
#include "../util/fileio.h"

namespace storage {

std::string LocalTimeStamp(bool withMillis) {
    const auto now = std::chrono::system_clock::now();
    const std::time_t t = std::chrono::system_clock::to_time_t(now);
    std::tm tmv{};
    localtime_s(&tmv, &t);
    char buf[40];
    if (withMillis) {
        const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(now.time_since_epoch()).count() % 1000;
        std::snprintf(buf, sizeof(buf), "%04d-%02d-%02d %02d:%02d:%02d.%03lld",
                      tmv.tm_year + 1900, tmv.tm_mon + 1, tmv.tm_mday,
                      tmv.tm_hour, tmv.tm_min, tmv.tm_sec, static_cast<long long>(ms));
    } else {
        std::snprintf(buf, sizeof(buf), "%04d-%02d-%02d %02d:%02d:%02d",
                      tmv.tm_year + 1900, tmv.tm_mon + 1, tmv.tm_mday,
                      tmv.tm_hour, tmv.tm_min, tmv.tm_sec);
    }
    return std::string(buf);
}

CsvWriter::~CsvWriter() { Close(); }

std::string CsvWriter::Escape(const std::string& s) {
    bool needQuote = s.find_first_of(",\"\r\n") != std::string::npos;
    if (!needQuote) return s;
    std::string out = "\"";
    for (char c : s) {
        if (c == '"') out += "\"\"";
        else out += c;
    }
    out += '"';
    return out;
}

bool CsvWriter::Open(const std::string& path, const std::string& header, std::string& err) {
    Close();
    // std::filesystem::path from a narrow string uses the ANSI code page, so on this
    // machine (D:\...\燃油检测\...) create_directories and file_size silently fail.
    const size_t slash = path.find_last_of("\\/");
    if (slash != std::string::npos) util::EnsureDirUtf8(path.substr(0, slash));

    // NOTE: fopen with "a" so an accidental restart never truncates earlier data.
    fp_ = util::FopenUtf8(path, "a");
    if (!fp_) {
        err = "cannot open CSV: " + path;
        return false;
    }
    // A restart appends to the same daily file, so the column header must be written
    // only when the file is new/empty - otherwise every restart inserts a stray line.
    const long long existing = util::FileSizeUtf8(path);
    const bool needHeader = (existing <= 0);
    bytes_ = existing > 0 ? existing : 0;
    path_ = path;
    rows_ = 0;
    if (needHeader) {
        std::fputs(header.c_str(), fp_);
        std::fputc('\n', fp_);
        bytes_ += static_cast<long long>(header.size()) + 1;
        std::fflush(fp_);
    }
    return true;
}

void CsvWriter::Close() {
    if (fp_) {
        std::fflush(fp_);
        std::fclose(fp_);
        fp_ = nullptr;
    }
}

bool CsvWriter::WriteRow(const std::vector<std::string>& fields) {
    if (!fp_) return false;
    std::ostringstream os;
    for (size_t i = 0; i < fields.size(); ++i) {
        if (i) os << ',';
        os << Escape(fields[i]);
    }
    std::fputs(os.str().c_str(), fp_);
    std::fputc('\n', fp_);
    bytes_ += static_cast<long long>(os.str().size()) + 1;
    ++rows_;
    // Flush every row: a test bench CSV must survive a crash / task-kill with no
    // more than the current sample lost (2 rows per second is cheap to flush).
    std::fflush(fp_);
    return true;
}

} // namespace storage
