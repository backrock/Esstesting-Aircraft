using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WpfAppUI.ViewModels;

using WpfAppUI.Model;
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
        private readonly PositioningViewModel _pos;
        private readonly BasicInfo _basic;
        private readonly ConditionsModel _cond;
        private readonly FlowRowsViewModel _flows;
        private readonly StatusBarViewModel _status;
        private readonly TrendFeedViewModel _trend;

        public ReportAutoSaver(LiveValuesViewModel live, AverageViewModel avgMain, AverageViewModel avgTemp,
                               AverageViewModel avgHeat, PositioningViewModel Pos, BasicInfo basic,
                               ConditionsModel cond, FlowRowsViewModel flows,
                               StatusBarViewModel status, TrendFeedViewModel trend)
        {
            _live = live;
            _avgMain = avgMain;
            _avgTemp = avgTemp;
            _avgHeat = avgHeat;
            _pos = Pos;
            _basic = basic;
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
            // 停止这一刻的实例编号先抓下来：报告是异步出的，等它落盘时「运行中」已经被收掉，
            // 不带编号会挂到列表第一条已完成实例上。
            var runId = AppHost.Current.Runs.Running?.RunId;
            _ = ExportAsync(why, withReport, runId);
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

        private async Task ExportAsync(string why, bool withReport, string? runId)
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

                // 1) 实时数据 xlsx：只给“不建试验实例”的流程（热电偶校准 / 热流校准）出。
                //    样品测试（mode=sample）的全过程数据已经按段写进 runs\<runId>\raw.json，
                //    再往 RYDATA 导一份一模一样的 xlsx 就是同一份数据存两处（用户 2026-12-25 口径：不存两份）。
                //    样品那轮的 xlsx 需要时在结果页「导出原始数据」按需出。
                if (mode != "sample")
                {
                    // 简表口径跟流程走：热电偶校准只看热电偶；热流校准不含热电偶。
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
                }
                else
                {
                    _status.AppendLog($"样品测试的全过程数据已写进实例 raw.json（{rawRows.Count} 行），不再另导实时数据 xlsx。");
                }

                // 2) 检测报告：只看报告表格有没有数据——有就出，没有就不出
                if (!withReport || reportRows.Count == 0)
                {
                    _status.AppendLog(reportRows.Count == 0
                        ? $"报告表格无数据（燃烧不足 {Interop.SegmentSink.MinReportSeconds} 秒），按要求不出检测报告（过程数据仍在实例 raw.json 里）。"
                        : "中途停止：按要求不出检测报告（过程数据仍在实例 raw.json 里）。");
                    // 样品流程该出报告却没有数据 = 报告不完整，这条试验判异常（不是已完成）。
                    if (withReport && mode == "sample" && reportRows.Count == 0)
                        AppHost.Current.Runs.FlagReportIncomplete(runId, $"报告表格无数据（样品段燃烧不足 {Interop.SegmentSink.MinReportSeconds} 秒）");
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
                var tcAvg = liveAvg is { AvgReady: true } ? liveAvg.Averages : null;
                var report = await Task.Run(() => ReportService.GenerateReport(
                    reportRows, _basic, BuildTestInfo(), mode, tcAvg));
                _status.AppendLog(report.Ok ? "检测报告已生成：" + report.Path : "检测报告生成失败：" + report.Error);
                // 样品测试没出成报告 = 报告不完整，这条试验判异常。
                if (!report.Ok && mode == "sample")
                    AppHost.Current.Runs.FlagReportIncomplete(runId, "报告生成失败：" + report.Error);
                // 报告归属该次试验实例：按停止那一刻抓下来的编号挂，不再靠“运行中 / 第一条已完成”猜。
                if (report.Ok && mode == "sample") AppHost.Current.Runs.AttachReport(report.Path, runId);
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

