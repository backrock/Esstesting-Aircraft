#include "csv_writer.h"
#include <chrono>
#include <ctime>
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
    const bool needQuote = s.find_first_of(",\"\r\n") != std::string::npos;
    if (!needQuote) return s;
    std::string out = "\"";
    for (char c : s) { if (c == '"') out += "\"\""; else out += c; }
    out += '"';
    return out;
}

bool CsvWriter::Open(const std::string& path, const std::string& header, std::string& err) {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    Close();
    const size_t slash = path.find_last_of("\\/");
    if (slash != std::string::npos) util::EnsureDirUtf8(path.substr(0, slash));
    fp_ = util::FopenUtf8(path, "a");
    if (!fp_) { err = "cannot open CSV: " + path; return false; }
    const long long existing = util::FileSizeUtf8(path);
    const bool needHeader = existing <= 0;
    bytes_ = existing > 0 ? existing : 0;
    path_ = path;
    rows_ = 0;
    if (needHeader) {
        if (std::fputs(header.c_str(), fp_) < 0 || std::fputc('\n', fp_) == EOF || std::fflush(fp_) != 0) {
            err = "cannot write CSV header: " + path;
            std::fclose(fp_); fp_ = nullptr; path_.clear();
            return false;
        }
        bytes_ += static_cast<long long>(header.size()) + 1;
    }
    return true;
}

void CsvWriter::Close() {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    if (fp_) { std::fflush(fp_); std::fclose(fp_); fp_ = nullptr; }
}

bool CsvWriter::IsOpen() const { std::lock_guard<std::recursive_mutex> lk(mu_); return fp_ != nullptr; }
std::string CsvWriter::Path() const { std::lock_guard<std::recursive_mutex> lk(mu_); return path_; }
size_t CsvWriter::RowCount() const { std::lock_guard<std::recursive_mutex> lk(mu_); return rows_; }
long long CsvWriter::BytesWritten() const { std::lock_guard<std::recursive_mutex> lk(mu_); return bytes_; }

bool CsvWriter::WriteRow(const std::vector<std::string>& fields) {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    if (!fp_) return false;
    std::ostringstream os;
    for (size_t i = 0; i < fields.size(); ++i) { if (i) os << ','; os << Escape(fields[i]); }
    const std::string row = os.str();
    if (std::fputs(row.c_str(), fp_) < 0 || std::fputc('\n', fp_) == EOF || std::fflush(fp_) != 0) return false;
    bytes_ += static_cast<long long>(row.size()) + 1;
    ++rows_;
    return true;
}

} // namespace storage
