#pragma once
// 曲线页的数据来源（历史 CSV / 旧台架样本 / 模拟曲线）。
//
// 2026-12-06：从 core_engine.cpp 整块搬出来。这里只有"找文件 + 认表头 + 拼 JSON"，
// 不碰设备、不碰线程、不碰配置；CoreEngine 只转调一次。
#include <string>

namespace trend {

// 最近一次有数据的曲线：先 rpt_*.csv，再 test_*/acq_*.csv，最后旧台架 RYdata 样本；
// 都没有（或 source == "sim"）时返回模拟曲线。source 目前只区分 "sim"。
std::string LoadLatest(const std::string& source);

// 用户手动选的一个 CSV：自动识别会话表（idx 开头）/ 报告宽表 / 旧台架表。
// 认不出来返回空串。
std::string LoadFile(const std::wstring& path);

} // namespace trend
