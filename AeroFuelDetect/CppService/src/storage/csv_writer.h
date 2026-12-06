#pragma once
// Minimal thread-safe CSV writer. Callers may query state while another thread
// is writing or closing a session.
//
// 2026-12-06：不再每行 fflush。行先攒在内存里，攒够 flush_rows 行（默认 100）
// 写一次盘；Close()/Flush() 会把剩下的行写完。数据真正落盘的时机：
//   - 攒够一批（实验中实时记录时自然发生）；
//   - 试验结束 Close / 关文件；
//   - 程序退出前 Flush()。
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
    // 把内存里还没落盘的行写完。
    bool Flush();
    std::string Path() const;
    size_t RowCount() const;
    long long BytesWritten() const;

    // 攒多少行写一次盘。0 表示每行都写（排错时可用）。
    void SetFlushRows(size_t rows) { flushRows_ = rows; }

private:
    bool FlushLocked();
    static std::string Escape(const std::string& s);
    mutable std::recursive_mutex mu_;
    FILE* fp_ = nullptr;
    std::string path_;
    size_t rows_ = 0;
    long long bytes_ = 0;
    std::string pending_;
    size_t pendingRows_ = 0;
    size_t flushRows_ = 100;
};

std::string LocalTimeStamp(bool withMillis);
}

