#pragma once
// Minimal CSV writer: writes a header once, appends rows, escapes quotes/commas.
#include <string>
#include <vector>
#include <cstdio>

namespace storage {

class CsvWriter {
public:
    ~CsvWriter();
    bool Open(const std::string& path, const std::string& header, std::string& err);
    void Close();
    bool IsOpen() const { return fp_ != nullptr; }
    bool WriteRow(const std::vector<std::string>& fields);
    const std::string& Path() const { return path_; }
    size_t RowCount() const { return rows_; }
    // Bytes currently in the file (existing content included): the caller uses it to
    // decide when to roll to the next part. A long run at 2 rows/s must not produce
    // one 300 MB CSV.
    long long BytesWritten() const { return bytes_; }

private:
    static std::string Escape(const std::string& s);
    FILE* fp_ = nullptr;
    std::string path_;
    size_t rows_ = 0;
    long long bytes_ = 0;
};

std::string LocalTimeStamp(bool withMillis);

} // namespace storage
