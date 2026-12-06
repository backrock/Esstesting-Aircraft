#pragma once
// 17-column report CSV: the exact column contract of the old program's
// RYdata1\*.csv header (Form1D.cs:1754), so the report template can still paste
// the whole block into its 原始数据 sheet without any column juggling.
//
// The old program's DATA rows did not match its own header: it wrote T1..T9
// (9 cells) while the header declared T1..T7, which shifted every following
// column by two (see Form1D.cs:1586..1621 vs :1754). That is a bug, not a
// contract; this writer keeps the header and puts each value in its own cell.
//
// Water / heat policy (site decision 2026-12-02):
//   * real channels win when BOTH decode to a plausible temperature and the
//     difference passes config report.min_delta_c (site runs it at 0, so any
//     difference counts; the old hard 1.0 degC gate silently threw away a real
//     15.1 / 15.6 pair and replaced it with the fallback numbers);
//   * otherwise the old program's own numbers are reproduced so a report can
//     still be produced with a dead water probe: waterIn <- T8, waterOut <-
//     T9 + 11, heatW <- coefficient x (waterOut - waterIn).
#include <map>
#include <string>
#include <vector>

#include "device/fuel_device.h"

namespace report {

struct RptRow {
    std::string date;          // YYYY-MM-DD
    int seconds = 0;           // seconds since the test started
    double tc[7] = {0, 0, 0, 0, 0, 0, 0};   // DM0..DM6, x0.1 degC
    double waterIn = 0.0;      // DM12 x0.01, or the fallback
    double waterOut = 0.0;     // DM14 x0.01, or the fallback
    double waterFlowLpm = 0.0; // IniSetting SCANSHUC29 (manual, not measured)
    double heatW = 0.0;        // coefficient x (waterOut - waterIn)
    double heatFluxKwM2 = 0.0; // the old report always printed 0 here
    double pressureKpa = 0.0;  // IniSetting SCANSHUC26
    double liquidTemp = 0.0;   // DM16 x0.01; ini SCANSHUC28 only when DM16 has no value
    double liquidFlowLpm = 0.0;// DM9 x0.1 (old TextBox8)
    bool realWater = false;    // true = the two water channels were usable
    // Old Form1D LabelJILU stage (0..12). The report averages per stage, exactly
    // like the old program summed only inside stage 3/5/7/11 and skipped the first
    // 120 ticks (Form1D.cs:1389/1417/1437/1523). Column 18 of the CSV; the report
    // sheet itself still pastes only the first 17 columns.
    int stage = 0;
};

// Header line, identical text to the old RYdata1 CSV (17 columns).
const char* CsvHeader();

// A water channel is usable when the raw word decodes to 5.00..120.00 degC and
// is neither 0 nor the 7FFF / 8000 open-circuit sentinel.
bool IsPlausibleTemp(unsigned int raw);

// One row from the polled DM block (plcWords index == DM offset).
// ini = IniSetting.ini [Parameter]; minDeltaC is the smallest water difference
// that still counts as a real measurement (config report.min_delta_c).
RptRow FromSnapshot(const device::DeviceSnapshot& snap,
                    const std::map<std::string, std::string>& ini,
                    int seconds, double minDeltaC);

std::string ToCsvLine(const RptRow& row);

// Writes the header when the file is new, then one row. UTF-8, comma separated.
// 2026-12-06：句柄保持打开，行先攒在内存里，攒够 200 行写一次盘；
// 路径变化（换一场试验）时自动把上一份写完再开新文件。
bool Append(const std::string& path, const RptRow& row, std::string& err);

// 把内存里剩下的行写完（试验结束 / 程序退出前必须调）。
void FlushCsv();
// 写完并关闭当前报告 CSV 的句柄。
void CloseCsv();

} // namespace report
