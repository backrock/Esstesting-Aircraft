#pragma once
// Builds 检测报告.xlsx from a report CSV.
//
// The fill itself is done by config\make_report.ps1 through Excel COM (the same
// route the old Form1D.cs Button1_Click used: open the template, paste the block,
// set the summary cells, SaveAs under a new name). This module only locates the
// files and launches PowerShell hidden, so both the console tool (main.cpp) and
// the DLL (core_api.cpp) can use one implementation.
#include <string>

namespace report {

// Newest data\rpt_*.csv under <dir>, or "" when there is none.
std::string NewestRptCsv(const std::string& dir);

// Template used when the caller passes none: <base>\config\检测报告.xlsx, else
// <base>\检测报告.xlsx.
std::string DefaultTemplate(const std::string& baseDir);

// Runs the script for one CSV. outPath may be "" => <base>\RYREPT2\<timestamp>.xlsx.
// Returns 0 on success and fills writtenPath; otherwise fills err.
// baseDir = folder that holds config\make_report.ps1, config\检测报告.xlsx and
// config\IniSetting.ini (the exe folder for the console tool, the DLL folder
// when called from the WPF client).
int BuildExcel(const std::string& baseDir, const std::string& csv,
               const std::string& outPath, const std::string& tplPath,
               std::string& writtenPath, std::string& err);

// Hidden CreateProcess + wait. -1 = could not start.
int SpawnHidden(const std::wstring& cmdline);

// 自动化流程跑完自动出报告：按 flowId 选模板、脚本和输出目录。
//   MAIN          -> 检测报告.xlsx  + make_report.ps1     -> RYREPT2
//   TEMP_CAL      -> RYTestReport1  + make_report_sub.ps1 -> RYREPT1
//   HEATFLUX_CAL  -> RYTestReport2  + make_report_sub.ps1 -> RYREPT2
//   HEAT_CAL      -> RYTestReport3  + make_report_sub.ps1 -> RYREPT3
//   SAMPLE_TEST   -> RYTestReport4  + make_report_sub.ps1 -> RYREPT4
// aborted=true 时文件名加 _ABORT 后缀，正常结束和手动停止/异常分开。
// csv 为空或无行时返回 2 并填 err（不生成空报告）。
int BuildAutoReport(const std::string& baseDir, const std::string& flowId,
                    const std::string& csv, const std::string& sampleNo,
                    int seconds, bool aborted,
                    std::string& writtenPath, std::string& err);

std::wstring Widen(const std::string& text);

} // namespace report
