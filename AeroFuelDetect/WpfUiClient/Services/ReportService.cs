using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    /// <summary>
    /// Excel 与检测报告全部归 WPF：数据源就是界面每秒平均出来的一行行（SampleRow），
    /// 不再读 C++ 的任何 CSV。写一份 17 列临时 CSV → Ui\config\make_report.ps1 出 xlsx。
    ///
    /// 四种口径（与现场一致）：
    ///   thermo      热电偶校准：时间 + T1~T7 + 热电偶平均值；检测报告套模板，只填热电偶段
    ///   heat        热流校准的数据简表：时间 + 水温/水流量/热流/热通量/流体压力·温度·流量（无热电偶）
    ///   data        样品测试的纯数据表（17 列，字段与 bin\检测报告.xlsx 的原始数据页一致）
    ///   heatreport  热流校准报告：WPF 直接生成（试验报告 + 原始数据 + 进出口水温两条曲线），
    ///               不含任何热电偶；不依赖 检测报告.xlsx 模板
    ///   sample      样品测试完整成功才套 bin\检测报告.xlsx 模板出检测报告
    /// </summary>
    public static class ReportService
    {
        /// <summary>
        /// make_report.ps1 认的固定表头（Import-Csv 按它取列）。
        /// Time 是“测试时间，s”（模板原始数据页第 2 列就是秒），Clock 是时刻，只在简表里当“时间”。
        /// </summary>
        private const string CsvHeader =
            "TDATE,Time,T1,T2,T3,T4,T5,T6,T7,T进口水温,T出口水温,水L/min,W,KW/M2,KPA,T流体温度,液体流量L/min,Sec,Clock,Note";

        public static string DataDir => Path.Combine(AppContext.BaseDirectory, "Ui", "data", "RYDATA");
        public static string ReportDir => Path.Combine(AppContext.BaseDirectory, "Ui", "data", "RYREPT2");

        /// <summary>热电偶校准 / 热流校准 / 样品纯数据表（都不套检测报告模板）。</summary>
        public static (bool Ok, string Path, string Error) ExportTable(IReadOnlyList<SampleRow> rows, string mode,
                                                                      string? suffixOverride = null)
        {
            var suffix = suffixOverride ?? (mode == "thermo" ? "热电偶校准" : mode == "heat" ? "热流校准" : "数据");
            // 文件名统一“名称_时间”：热流校准实时数据_20261219_203015.xlsx
            var outPath = Path.Combine(DataDir, suffix + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".xlsx");
            return Run(rows, outPath, mode, null);
        }

        /// <summary>
        /// 检测报告：样品测试套 bin\检测报告.xlsx 模板（BasicInfo + 原始数据整块）；
        /// 热电偶校准（mode=thermo）用同一模板但只填热电偶段平均值；
        /// 热流校准（mode=heatreport）由脚本另搭一张不含热电偶、进口/出口水温两条曲线的报告。
        /// tcAverages 传界面冻结的 T1..T7（7 个），脚本据此写 B14..I14 与 F15，
        /// 不再从行数据重算，保证报告与界面同一组数；传 null 才回落脚本自算。
        /// </summary>
        public static (bool Ok, string Path, string Error) GenerateReport(IReadOnlyList<SampleRow> rows, BasicInfo? basic,
                                                                          IReadOnlyDictionary<string, string>? testInfo = null,
                                                                          string mode = "sample",
                                                                          IReadOnlyList<double>? tcAverages = null)
        {
            // 文件名统一“名称_时间”：热流校准报告_20261219_203015.xlsx / 热电偶校准报告_… / 检测报告_…
            var title = mode == "heatreport" ? "热流校准报告"
                      : (mode == "cal" || mode == "thermo") ? "热电偶校准报告"
                      : "检测报告";
            var outPath = Path.Combine(ReportDir, title + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".xlsx");

            string? avgJson = null;
            if (tcAverages is { Count: 7 })
            {
                // AVG = T2~T6 平均（旧 Form1D.cs:2174 PJT8 的口径）
                var avgFive = (tcAverages[1] + tcAverages[2] + tcAverages[3] + tcAverages[4] + tcAverages[5]) / 5.0;
                avgJson = JsonSerializer.Serialize(new Dictionary<string, double>
                {
                    ["T1"] = tcAverages[0], ["T2"] = tcAverages[1], ["T3"] = tcAverages[2],
                    ["T4"] = tcAverages[3], ["T5"] = tcAverages[4], ["T6"] = tcAverages[5],
                    ["T7"] = tcAverages[6], ["AVG"] = avgFive
                });
            }
            return Run(rows, outPath, mode, basic, testInfo, avgJson);
        }

        private static (bool Ok, string Path, string Error) Run(IReadOnlyList<SampleRow> rows, string outPath, string mode,
                                                               BasicInfo? basic, IReadOnlyDictionary<string, string>? testInfo = null,
                                                               string? avgJson = null)
        {
            try
            {
                rows ??= Array.Empty<SampleRow>();
                var baseDir = AppContext.BaseDirectory;
                var script = Path.Combine(baseDir, "Ui", "config", "make_report.ps1");
                if (!File.Exists(script)) return (false, "", "报告脚本不存在：" + script);

                // 模板属于资源文件，只在 Assets 下放一份（不进 Ui\config）；旧的 bin 路径保留兼容，找到就用。
                string? template = null;
                foreach (var cand in new[]
                {
                    Path.Combine(baseDir, "Assets", "Legacy", "检测报告.xlsx"),
                    Path.Combine(baseDir, "..", "Assets", "Legacy", "检测报告.xlsx"),
                    Path.Combine(baseDir, "检测报告.xlsx"),
                    Path.Combine(baseDir, "Ui", "config", "检测报告.xlsx")
                })
                {
                    if (File.Exists(cand)) { template = cand; break; }
                }
                template ??= Path.Combine(baseDir, "..", "Assets", "Legacy", "检测报告.xlsx");
                if ((mode == "sample" || mode == "cal") && !File.Exists(template))
                    return (false, "", "报告模板不存在：" + template);

                var dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var csv = Path.GetTempFileName();
                File.WriteAllText(csv, BuildCsv(rows), new UTF8Encoding(true));

                var args = new List<string>
                {
                    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                    "-Csv", csv, "-Out", outPath, "-Template", template,
                    "-IniPath", IniSettingStore.ConfigPath, "-Mode", mode
                };
                if (basic is not null)
                {
                    // 旧 Form1B 十项，键名沿用报告脚本里的 SCANSHUC1..10；只作为参数传入，不落 ini。
                    // 旧 Form1B 十项，键名沿用报告脚本里的 SCANSHUC1..10，顺序按旧 Form1B.cs 的
                    // 框位（1 样品名称 / 2 检测依据 / 3 规格型号 / 4 环境温度 / 5 环境湿度 /
                    // 6 设备编号 / 7 燃油类型 / 8 报告编号 / 9 检测日期 / 10 防火时间），
                    // 与 make_report.ps1 的单元格对位（G2←2 检测依据、B3←3 规格型号）一致。
                    var map = new Dictionary<string, string>
                    {
                        ["SCANSHUC1"] = basic.SampleName ?? "",
                        ["SCANSHUC2"] = basic.TestBasis ?? "",
                        ["SCANSHUC3"] = basic.SpecModel ?? "",
                        ["SCANSHUC4"] = basic.AmbientTemp ?? "",
                        ["SCANSHUC5"] = basic.AmbientHumidity ?? "",
                        ["SCANSHUC6"] = basic.DeviceNo ?? "",
                        ["SCANSHUC7"] = basic.FuelType ?? "",
                        ["SCANSHUC8"] = basic.ReportNo ?? "",
                        ["SCANSHUC9"] = basic.TestDate ?? "",
                        // 防火时间用同一个键 SCANSHUC40（秒）；脚本 I4 写“防火时间min”时自己除以 60。
                        ["SCANSHUC40"] = basic.FireSeconds ?? ""
                    };
                    args.Add("-BasicInfoJson");
                    args.Add(JsonSerializer.Serialize(map));
                }
                if (testInfo is not null)
                {
                    // 试验边界条件九项（SCANSHUC21..29）：现场手填优先，手填没有的由 WPF 用
                    // PLC 50 字块补；两者都没有就是空串，脚本会把单元格留空，不再回落 ini。
                    args.Add("-TestInfoJson");
                    args.Add(JsonSerializer.Serialize(testInfo));
                }
                if (avgJson is not null)
                {
                    // 界面冻结的 T1..T7 + AVG：脚本直接写 B14..I14 / F15，不再自己重算。
                    args.Add("-AvgJson");
                    args.Add(avgJson);
                }

                var run = RunProcess("pwsh.exe", args.ToArray());
                if (run.Code < 0) run = RunProcess("powershell.exe", args.ToArray());
                try { File.Delete(csv); } catch (Exception ex) { AppHost.Current.Log.Append("报告临时 CSV 删除失败：" + ex.Message); }
                if (run.Code < 0) return (false, "", "无法启动 PowerShell（pwsh.exe / powershell.exe）。");
                if (run.Code != 0) return (false, "", "报告脚本失败，rc=" + run.Code + "：" + run.Output);
                if (!File.Exists(outPath)) return (false, "", "脚本返回 0 但没有生成文件：" + outPath);
                return (true, outPath, "");
            }
            catch (Exception ex)
            {
                return (false, "", ex.Message);
            }
        }

        private static string BuildCsv(IReadOnlyList<SampleRow> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine(CsvHeader);
            foreach (var r in rows)
            {
                sb.Append(Csv(r.Date)).Append(',')
                  // 第一列“时间”：有 HH:mm:ss.fff 时刻就写时刻（用户要求跳秒修好后显示时间戳），
                  // 时刻为空才回落秒数；末段 Sec 列仍保留秒，脚本算燃烧时长靠它。
                  .Append(Csv(string.IsNullOrWhiteSpace(r.Time)
                      ? r.TestSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                      : r.Time)).Append(',')
                  .Append(N(r.T1)).Append(',').Append(N(r.T2)).Append(',').Append(N(r.T3)).Append(',')
                  .Append(N(r.T4)).Append(',').Append(N(r.T5)).Append(',').Append(N(r.T6)).Append(',')
                  .Append(N(r.T7)).Append(',')
                  .Append(N(r.WaterIn)).Append(',').Append(N(r.WaterOut)).Append(',')
                  .Append(N(r.WaterRate)).Append(',').Append(N(r.HeatRate)).Append(',')
                  .Append(N(r.HeatFlux)).Append(',').Append(N(r.PressureKpa)).Append(',')
                  .Append(N(r.FluidTemp)).Append(',').Append(N(r.Flow)).Append(',')
                  .Append(r.TestSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                  .Append(Csv(r.Time)).Append(',')
                  .Append(Csv(r.Note)).AppendLine();
            }
            return sb.ToString();
        }

        /// <summary>数值列：非有限值留空，其余按不变文化输出（ps1 再把空串跳过）。</summary>
        private static string N(double v) => double.IsFinite(v)
            ? v.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)
            : "";

        private static string Csv(string? s)
        {
            s ??= "";
            return s.Contains(',') || s.Contains('"') || s.Contains('\n')
                ? "\"" + s.Replace("\"", "\"\"") + "\""
                : s;
        }

        private static (int Code, string Output) RunProcess(string exe, string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                foreach (var a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                if (p is null) return (-1, "");
                var so = p.StandardOutput.ReadToEndAsync();
                var se = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(300_000))
                {
                    try { p.Kill(true); } catch (Exception ex) { AppHost.Current.Log.Append("报告进程终止失败：" + ex.Message); }
                    return (124, "timeout");
                }
                var output = (so.GetAwaiter().GetResult() + " " + se.GetAwaiter().GetResult()).Trim();
                return (p.ExitCode, output);
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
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

