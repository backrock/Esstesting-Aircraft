using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using WpfAppUI.Model;

namespace WpfAppUI.Services
{
    /// <summary>
    /// Excel 与检测报告全部归 WPF：数据源就是界面每秒平均出来的一行行（SampleRowModel），
    /// 不读 C++ 的任何 CSV。写 Excel 走 ExcelReportService（进程内 STA 线程 + 复用同一个隐藏 Excel），
    /// 不再起 pwsh 进程跑 make_report.ps1 —— 那份脚本保留当命令行工具，程序里不再调用。
    ///
    /// 五种口径（与现场一致）：
    ///   thermo      热电偶校准：时间 + T1~T7 + 热电偶平均值；检测报告套模板，只填热电偶段
    ///   heat        热流校准的数据简表：时间 + 水温/水流量/热流/热通量/流体压力·温度·流量（无热电偶）
    ///   data        样品测试的纯数据表（17 列，字段与 Assets\Legacy\检测报告.xlsx 的原始数据页一致）
    ///   heatreport  热流校准报告：程序内直接搭页（试验报告 + 原始数据 + 进出口水温两条曲线），
    ///               不含任何热电偶；不依赖 检测报告.xlsx 模板
    ///   sample/cal  样品测试 / 热电偶校准报告：套 Assets\Legacy\检测报告.xlsx 模板
    /// </summary>
    public static class ReportService
    {
        public static string DataDir => Path.Combine(AppContext.BaseDirectory, "Ui", "data", "RYDATA");
        public static string ReportDir => Path.Combine(AppContext.BaseDirectory, "Ui", "data", "RYREPT2");

        /// <summary>热电偶校准 / 热流校准 / 样品纯数据表（都不套检测报告模板）。</summary>
        public static (bool Ok, string Path, string Error) ExportTable(IReadOnlyList<SampleRowModel> rows, string mode,
                                                                      string? suffixOverride = null)
        {
            var suffix = suffixOverride ?? (mode == "thermo" ? "热电偶校准" : mode == "heat" ? "热流校准" : "数据");
            // 文件名统一“名称_时间”：热流校准实时数据_20261219_203015.xlsx
            var outPath = Path.Combine(DataDir, suffix + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".xlsx");
            return Run(rows, outPath, mode, null);
        }

        /// <summary>
        /// 检测报告：样品测试 / 热电偶校准套 Assets\Legacy\检测报告.xlsx 模板（BasicInfoModel + 原始数据整块）；
        /// 热流校准（mode=heatreport）自己搭一张不含热电偶、进口/出口水温两条曲线的报告。
        /// results 传这条试验的结论值（run.json 的 results 段）：七路定版均值、常温、热流速率都从里面取，
        /// 报告不再从行数据重算，保证重建出来的报告跟现场那份是同一组数。
        /// </summary>
        public static (bool Ok, string Path, string Error) GenerateReport(IReadOnlyList<SampleRowModel> rows, BasicInfoModel? basic,
                                                                          IReadOnlyDictionary<string, string>? testInfo = null,
                                                                          string mode = "sample",
                                                                          RunResults? results = null,
                                                                          IReadOnlyList<SampleRowModel>? fullRows = null)
        {
            // 文件名统一“名称_样品_时间”：检测报告_动力软管组件_20261219_203015.xlsx；
            // 只有样品测试的报告才带样品名——两个校准跟样品无关（用户 2026-12-24 口径），
            // 校准报告文件名就是“热电偶校准报告_时间 / 热流校准报告_时间”。
            var title = mode == "heatreport" ? "热流校准报告"
                      : (mode == "cal" || mode == "thermo") ? "热电偶校准报告"
                      : "检测报告";
            var sample = mode == "sample" ? (basic?.SampleName ?? "").Trim() : "";
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var name = sample.Length == 0 ? title + "_" + stamp : title + "_" + sample + "_" + stamp;
            var outPath = Path.Combine(ReportDir, name + ".xlsx");
            return Run(rows, outPath, mode, basic, testInfo, results, fullRows);
        }

        private static (bool Ok, string Path, string Error) Run(IReadOnlyList<SampleRowModel> rows, string outPath, string mode,
                                                               BasicInfoModel? basic, IReadOnlyDictionary<string, string>? testInfo = null,
                                                               RunResults? results = null,
                                                               IReadOnlyList<SampleRowModel>? fullRows = null)
        {
            try
            {
                rows ??= Array.Empty<SampleRowModel>();
                var baseDir = AppContext.BaseDirectory;

                // 模板只在 Assets\Legacy 放一份：Debug-x64 直接吃源码目录（bin 的上一级，csproj 只在
                // 非 Debug-x64 时才把它复制到输出目录），所以两种落位各试一次即可。
                var template = Path.Combine(baseDir, "Assets", "Legacy", "检测报告.xlsx");
                if (!File.Exists(template))
                    template = Path.GetFullPath(Path.Combine(baseDir, "..", "Assets", "Legacy", "检测报告.xlsx"));
                if ((mode == "sample" || mode == "cal") && !File.Exists(template))
                    return (false, "", "报告模板不存在：" + template);

                var dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                // 旧 Form1B 九项，键名沿用旧工程的 SCANSHUC1..9（只在这里内存里传，不落 ini）。
                // 顺序按旧 Form1B.cs 的框位（1 样品名称 / 2 检测依据 / 3 规格型号 / 4 环境温度 /
                // 5 环境湿度 / 6 设备编号 / 7 燃油类型 / 8 报告编号 / 9 检测日期）。
                // 原第 10 项“防火时间”已删：Excel 里那格走 SCANSHUC40，由 ExcelReportService 读 ini 兜底。
                var basicMap = new Dictionary<string, string>();
                if (basic is not null)
                {
                    basicMap["SCANSHUC1"] = basic.SampleName ?? "";
                    basicMap["SCANSHUC2"] = basic.TestBasis ?? "";
                    basicMap["SCANSHUC3"] = basic.SpecModel ?? "";
                    basicMap["SCANSHUC4"] = basic.AmbientTemp ?? "";
                    basicMap["SCANSHUC5"] = basic.AmbientHumidity ?? "";
                    basicMap["SCANSHUC6"] = basic.DeviceNo ?? "";
                    basicMap["SCANSHUC7"] = basic.FuelType ?? "";
                    basicMap["SCANSHUC8"] = basic.ReportNo ?? "";
                    basicMap["SCANSHUC9"] = basic.TestDate ?? "";
                }
                var testMap = testInfo ?? new Dictionary<string, string>();

                // 全部进程内直写 Excel：复用同一个隐藏 Excel 实例，数据整块写，不逐格跨进程拷贝。
                (bool Ok, string Error) res;
                var writer = ExcelReportService.Instance;
                if (mode is "data" or "thermo" or "heat")
                    res = writer.WriteSimpleTableAsync(rows, mode, outPath).GetAwaiter().GetResult();
                else if (mode is "sample" or "cal" or "heatreport")
                    // 三类报告统一套 Assets\Legacy\检测报告.xlsx：版式/字体/图表一致，热流只是换内容
                    res = writer.WriteTemplateReportAsync(rows, template!, outPath, mode, basicMap, testMap,
                                                          results, IniService.ConfigPath, fullRows).GetAwaiter().GetResult();
                else
                    return (false, "", "未知的报告口径：" + mode);

                if (!res.Ok) return (false, "", res.Error);
                if (!File.Exists(outPath)) return (false, "", "写入完成但没有生成文件：" + outPath);
                return (true, outPath, "");
            }
            catch (Exception ex)
            {
                return (false, "", ex.Message);
            }
        }

        /// <summary>把产物目录交给资源管理器；目录不存在就先建，保证按钮点了永远有反应。</summary>
        public static bool OpenFolder(string dir, out string detail)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir)) { detail = "目录为空"; return false; }
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
                detail = dir;
                return true;
            }
            catch (Exception ex)
            {
                detail = ex.Message;
                return false;
            }
        }
    }
}
