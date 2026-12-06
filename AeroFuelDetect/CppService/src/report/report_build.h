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

// Template used when the caller passes none: <base>\Ui\config\检测报告.xlsx, else
// <base>\检测报告.xlsx.
std::string DefaultTemplate(const std::string& baseDir);

// Runs the script for one CSV. outPath may be "" => <base>\Ui\data\RYREPT2\<timestamp>.xlsx.
// Returns 0 on success and fills writtenPath; otherwise fills err.
// baseDir = <bin>: the script/template live in Ui\config, IniSetting.ini in
// Engine\config, and the newest rpt_*.csv is looked up in Engine\data.
int BuildExcel(const std::string& baseDir, const std::string& csv,
               const std::string& outPath, const std::string& tplPath,
               std::string& writtenPath, std::string& err);

// Hidden CreateProcess + wait. -1 = could not start.
int SpawnHidden(const std::wstring& cmdline);

// 2026-12-06：BuildAutoReport（自动流程跑完自动出报告）已删除。
// 报告只走 BuildExcel 一条路，由界面按钮触发。

std::wstring Widen(const std::string& text);

} // namespace report
