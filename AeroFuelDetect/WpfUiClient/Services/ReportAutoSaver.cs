using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 试验停止即自动导出，不再需要人点按钮：
    ///   数据来源 = 刚跑完的那条流程的 FlowTable（每秒平均追加的行），不读 C++ 的任何 CSV；
    ///   热电偶校准 / 样品测试 → 只要有数据就同时出数据 Excel + 检测报告（同一模板）；
    ///   中途停止 / 关火 / 异常照样出，不再要求流程跑完 Done；一行数据都没有才两个都不出。
    ///   报告里的平均值用界面冻结的 T1..T7 + AVG，不另算。
    /// 触发点有三个：流程结束、回原点、手动关火（都由 CoreBridge / TestFlowEngine 送进来）。
    /// </summary>
    public sealed class ReportAutoSaver
    {
        private int _busy;
        private readonly LiveValuesViewModel _live;
        // 三条流程各一份平均值，报告按“刚跑完的那条流程”取自己那份，互不串台。
        private readonly AverageViewModel _avgMain;
        private readonly AverageViewModel _avgTemp;
        private readonly AverageViewModel _avgHeat;
        private readonly EnvironmentViewModel _env;
        private readonly ConditionsViewModel _cond;
        private readonly FlowRowsViewModel _flows;
        private readonly StatusBarViewModel _status;
        private readonly TrendFeedViewModel _trend;

        public ReportAutoSaver(LiveValuesViewModel live, AverageViewModel avgMain, AverageViewModel avgTemp,
                               AverageViewModel avgHeat, EnvironmentViewModel env,
                               ConditionsViewModel cond, FlowRowsViewModel flows,
                               StatusBarViewModel status, TrendFeedViewModel trend)
        {
            _live = live;
            _avgMain = avgMain;
            _avgTemp = avgTemp;
            _avgHeat = avgHeat;
            _env = env;
            _cond = cond;
            _flows = flows;
            _status = status;
            _trend = trend;
        }

        /// <summary>
        /// 是否正在落盘（数据 Excel / 检测报告）。导出在进程内直接写 Excel，一两秒，
        /// 「查看报告」按钮靠这个判断先给“正在生成报告”的提示，避免目录里一时没有文件。
        /// </summary>
        public bool IsBusy => Volatile.Read(ref _busy) == 1;

        /// <param name="withReport">true = 数据 Excel + 检测报告；false = 只保存数据 Excel。
        /// 样品测试中途“停止”只存数据，不出报告（2026-12-17 现场要求）。</param>
        public void OnRunStopped(string why = "", bool withReport = true)
        {
            if (!_flows.ReportArmed) return;
            _flows.ReportArmed = false;
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
            _ = ExportAsync(why, withReport);
        }

        /// <summary>
        /// 旧 Form1D 手填九项（SCANSHUC21..29）→ 检测报告。
        /// 流体压力 / 流体流量 / 流体温度三路只认曲线（网口 I/O 模块实测）；
        /// 曲线没值（断线、通道无效）回落到界面手填，再没值就留空。
        /// 不从 PLC 50 字块取（那三个字旧工程就没当温度/流量用）。ini 里的手填值照旧保留不删。
        /// </summary>
        private Dictionary<string, string> BuildTestInfo()
        {
            static string T(string? s) => string.IsNullOrWhiteSpace(s) ? "" : s!.Trim();
            static string Curve(double v, string fmt) =>
                double.IsFinite(v) && Math.Abs(v) > 1e-9 ? v.ToString(fmt, CultureInfo.InvariantCulture) : "";

            // 26 流体压力：曲线是 bar，报告字段写 kPa（与表格列一致）。
            var press = Curve(_live.TrendP * 100.0, "F0");
            if (press.Length == 0) press = T(_cond.BC6);
            // 28 流体温度：曲线 ℃。
            var temp = Curve(_live.TrendT, "F1");
            if (temp.Length == 0) temp = T(_cond.BC8);
            // 27 流体流量：曲线 L/min。
            var flow = Curve(_live.TrendF, "F2");
            if (flow.Length == 0) flow = T(_cond.BC7);

            return new Dictionary<string, string>
            {
                ["SCANSHUC21"] = T(_cond.BC1),        // 气流速度 m/s
                ["SCANSHUC22"] = T(_cond.BC2),        // 管道内径 mm
                ["SCANSHUC23"] = T(_cond.BC3),        // 振动频率 Hz
                ["SCANSHUC24"] = T(_cond.BC4),        // 振幅 mm
                ["SCANSHUC25"] = T(_cond.BC5),        // 加速度 g
                ["SCANSHUC26"] = press,            // 流体压力 kPa（曲线实测）
                ["SCANSHUC27"] = flow,             // 流体流量 L/min（曲线实测）
                ["SCANSHUC28"] = temp,             // 流体温度 ℃（曲线实测）
                ["SCANSHUC29"] = T(_cond.BC9)         // 水流速率 L/min（设定值，PLC 无对应字）
            };
        }

        private async Task ExportAsync(string why, bool withReport)
        {
            try
            {
                // 出哪张表、用哪个模板，跟着“刚跑完的那条流程”的 FlowTable 走，
                // 不看当前停在哪一页。
                var flowTable = AppHost.Current.Engine.CurrentTable ?? _flows.SampleFlow;
                var mode = flowTable.ReportMode;
                // 两条线分开：报告表格（燃烧满 120 秒之后的行）与全过程数据（从到位起每秒一条）。
                var reportRows = flowTable.Rows.ToList();
                var rawRows = flowTable.RawRows.Count > 0 ? flowTable.RawRows.ToList() : reportRows;
                if (rawRows.Count == 0)
                {
                    _status.AppendLog("试验结束（" + why + "）：本次没有采到任何数据行，数据表和报告都不出。");
                    return;
                }

                _status.AppendLog($"试验结束（{why}）：全过程 {rawRows.Count} 行、报告表格 {reportRows.Count} 行，开始导出…");

                // 1) RYDATA：全过程实时数据（0~120 秒也在内，每个燃烧段都记）
                // 简表口径跟流程走：样品测试 17 列全字段；热电偶校准只看热电偶；热流校准不含热电偶。
                var rawMode = mode switch
                {
                    "cal" => "thermo",      // 报告口径 cal（模板检测报告），实时简表仍是 thermo 七路热电偶
                    "thermo" => "thermo",
                    "heatreport" => "heat",
                    _ => "data"
                };
                var table = await Task.Run(() => ReportService.ExportTable(rawRows, rawMode,
                    (flowTable.ExportTitle is null ? "" : flowTable.ExportTitle) + "实时数据"));
                _status.AppendLog(table.Ok ? "实时数据已导出：" + table.Path : "实时数据导出失败：" + table.Error);

                // 2) 检测报告：只看报告表格有没有数据——有就出，没有就不出
                if (!withReport || reportRows.Count == 0)
                {
                    _status.AppendLog(reportRows.Count == 0
                        ? "报告表格无数据（燃烧不足 120 秒），按要求不出检测报告。"
                        : "中途停止：只保存数据 Excel，按要求不出检测报告。");
                    return;
                }

                // 检测报告吃报告表格的行（燃烧满 120 秒之后），不吃全过程数据。
                // 热电偶均值只有热电偶校准那一条流程有；热流校准报告里不含热电偶。
                AverageViewModel? liveAvg = mode switch
                {
                    "cal" => _avgTemp,
                    "thermo" => _avgTemp,
                    "heatreport" => null,
                    _ => _avgMain
                };
                var tcAvg = liveAvg is { AvgReady: true }
                    ? new[] { liveAvg.AvgT1, liveAvg.AvgT2, liveAvg.AvgT3, liveAvg.AvgT4, liveAvg.AvgT5, liveAvg.AvgT6, liveAvg.AvgT7 }
                    : null;
                var report = await Task.Run(() => ReportService.GenerateReport(
                    reportRows, _env.BasicInfo, BuildTestInfo(), mode, tcAvg));
                _status.AppendLog(report.Ok ? "检测报告已生成：" + report.Path : "检测报告生成失败：" + report.Error);
                // 报告归属该次试验实例（只有样品测试报告带样品名，也只回填样品测试的实例）。
                if (report.Ok && mode == "sample") AppHost.Current.Runs.AttachReport(report.Path);
            }
            catch (Exception ex)
            {
                _status.AppendLog("自动导出失败：" + ex.Message);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }
    }
}

