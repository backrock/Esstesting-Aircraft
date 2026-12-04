#pragma once
// Minimal thread-safe CSV writer. Callers may query state while another thread
// is writing or closing a session.
#include <cstdio>
#include <mutex>
#include <string>
#include <vector>

namespace storage {
class CsvWriter {
public:
    ~CsvWriter();
    bool Open(const std::string& path, const std::string& header, std::string& err);
    void Close();
    bool IsOpen() const;
    bool WriteRow(const std::vector<std::string>& fields);
    std::string Path() const;
    size_t RowCount() const;
    long long BytesWritten() const;

private:
    static std::string Escape(const std::string& s);
    mutable std::recursive_mutex mu_;
    FILE* fp_ = nullptr;
    std::string path_;
    size_t rows_ = 0;
    long long bytes_ = 0;
};

std::string LocalTimeStamp(bool withMillis);
}
