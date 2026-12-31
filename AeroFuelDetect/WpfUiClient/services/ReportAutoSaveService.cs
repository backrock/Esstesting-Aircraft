using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WpfAppUI.Model;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 试验停止即自动导出，不再需要人点按钮：
    ///   数据来源 = 刚跑完的那条流程的 FlowTableModel（每秒平均追加的行），不读 C++ 的任何 CSV；
    ///   热电偶校准 / 样品测试 → 只要有数据就同时出数据 Excel + 检测报告（同一模板）；
    ///   中途停止 / 关火 / 异常照样出，不再要求流程跑完 Done；一行数据都没有才两个都不出。
    ///   报告里的平均值用界面冻结的 T1..T7 + AVG，不另算。
    /// 触发点只有一个：流程收尾（BridgeService.RequestExport）—— 正常完成 / 停止 / 回原点 / 异常。
    /// 判“出不出报告”只看全过程采集行数，不看“满 120 秒后的报告表格行数”（用户 2026-12-30 口径）。
    /// </summary>
    public sealed class ReportAutoSaveService
    {
        private int _busy;
        private readonly LiveValuesModel _live;
        // 三条流程各一份平均值，报告按“刚跑完的那条流程”取自己那份，互不串台。
        private readonly AverageModel _avgMain;
        private readonly AverageModel _avgTemp;
        private readonly AverageModel _avgHeat;
        private readonly PositioningModel _pos;
        private readonly BasicInfoModel _basic;
        private readonly ConditionsModel _cond;
        private readonly FlowRowsModel _flows;
        private readonly StatusBarModel _status;
        private readonly TrendFeedModel _trend;

        public ReportAutoSaveService(LiveValuesModel live, AverageModel avgMain, AverageModel avgTemp,
                               AverageModel avgHeat, PositioningModel Pos, BasicInfoModel basic,
                               ConditionsModel cond, FlowRowsModel flows,
                               StatusBarModel status, TrendFeedModel trend)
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

        /// <param name="why">收尾原因（流程完成 / 中途停止 / 回原点 / 异常停止），只写进日志和试验实例。</param>
        public void OnRunStopped(string why = "")
        {
            if (!_flows.ReportArmed) return;
            _flows.ReportArmed = false;
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
            // 停止这一刻的实例编号先抓下来：报告是异步出的，等它落盘时「运行中」已经被收掉，
            // 不带编号会挂到列表第一条已完成实例上。
            // 停止这一刻的实例编号先抓下来：BridgeService 的顺序是"先收实例、再导出"，此刻 Running 已经没了，
            // 所以接着取 RunService 记下的"刚收口那条"（2026-12-31 实测：只认 Running 会拿到 null，
            // 结论值就写不进 run.json，结果页重建才一直说没数据）。
            var runId = AppHost.Current.Runs.Running?.RunId ?? AppHost.Current.Runs.LastClosedRunId;
            _status.AppendLog("报告将挂到实例：" + (string.IsNullOrEmpty(runId) ? "（没抓到编号）" : runId));
            _ = ExportAsync(why, runId);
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

        /// <summary>
        /// 这条试验的结论值（写进 run.json 的 results 段）：跑的时候一次算好。
        /// 只收小数据——七路定版均值、常温、热流速率、实测流体、定位、各段行数与燃烧秒、收尾原因；
        /// 过程行仍然只躺在 raw.json 里，不往 run.json 复制（2026-12-31 用户口径）。
        /// </summary>
        private RunResults BuildResults(string why, double[]? thermoAverage, IReadOnlyList<SampleRowModel> rawRows)
        {
            // 七路取值：1#~7# 顺序
            static double ThermoOf(SampleRowModel row, int channel) => channel switch
            {
                0 => row.T1,
                1 => row.T2,
                2 => row.T3,
                3 => row.T4,
                4 => row.T5,
                5 => row.T6,
                _ => row.T7
            };
            // 均值：跳过非数和 0（0 表示这一路没读到，不参与平均）；一个有效值都没有就给 null
            static double? Mean(IReadOnlyList<SampleRowModel> rows, Func<SampleRowModel, double> selector)
            {
                double sum = 0;
                int count = 0;
                foreach (var row in rows)
                {
                    double value = selector(row);
                    if (!double.IsFinite(value) || Math.Abs(value) < 1e-9) continue;
                    sum += value;
                    count++;
                }
                return count == 0 ? null : sum / count;
            }

            var results = new RunResults
            {
                ThermoAverage = thermoAverage,
                EndReason = why ?? ""
            };

            // 预热段开头 3 行就是常温（燃烧还没起来）：七路均值 + 热流速率 / 热通量 → 「试验后校准数据」
            var ambientRows = rawRows.Where(row => row.Segment == "预热").Take(3).ToList();
            if (ambientRows.Count > 0)
            {
                var ambientThermo = new double[7];
                for (int channel = 0; channel < 7; channel++)
                {
                    // 跟热流一样跳过非数与 0（0 表示这一路没读到），一路都没有就给 NaN → 报告留空
                    var values = ambientRows
                        .Select(row => ThermoOf(row, channel))
                        .Where(value => double.IsFinite(value) && Math.Abs(value) > 1e-9)
                        .ToList();
                    ambientThermo[channel] = values.Count == 0 ? double.NaN : values.Average();
                }
                results.AmbientThermo = ambientThermo;
            }
            results.AmbientHeatRate = Mean(ambientRows, row => row.HeatRate);
            results.AmbientHeatFlux = Mean(ambientRows, row => row.HeatFlux);

            // 热流段满 120 秒之后的均值 → 「实验前校准数据」的热流速率
            var heatRateRows = rawRows
                .Where(row => row.Segment == "热流段" && row.TestSeconds >= SegmentService.MinReportSeconds)
                .ToList();
            results.HeatRatePre = Mean(heatRateRows, row => row.HeatRate);

            // 实测流体三项：从后往前取最后一个有效读数（压力曲线是 bar，报告写 kPa）
            for (int index = rawRows.Count - 1; index >= 0; index--)
            {
                var row = rawRows[index];
                if (results.Fluid.Pressure is null && double.IsFinite(row.Pressure) && Math.Abs(row.Pressure) > 1e-9)
                    results.Fluid.Pressure = row.Pressure * 100.0;
                if (results.Fluid.Flow is null && double.IsFinite(row.Flow) && Math.Abs(row.Flow) > 1e-9)
                    results.Fluid.Flow = row.Flow;
                if (results.Fluid.Temp is null && double.IsFinite(row.FluidTemp) && Math.Abs(row.FluidTemp) > 1e-9)
                    results.Fluid.Temp = row.FluidTemp;
                if (results.Fluid.Pressure is not null && results.Fluid.Flow is not null && results.Fluid.Temp is not null) break;
            }

            // 定位：最后一次下发的 8 字坐标 + 目标位置 + 实到读数
            results.Position = new RunPositionResult
            {
                Words = _pos.LastPosWords,
                TargetHeight = _pos.TargetHeightText,
                TargetDist = _pos.TargetDistText,
                ArRot = _pos.ArRot,
                ArHeight = _pos.ArHeight,
                ArDist = _pos.ArDist
            };

            // 各段结局：行数、燃烧了多少秒（段内最后一行那个秒数）、起止时刻
            var segments = new List<RunSegmentResult>();
            RunSegmentResult? openSegment = null;
            string openName = "";
            foreach (var row in rawRows)
            {
                var name = string.IsNullOrEmpty(row.Segment) ? "未分段" : row.Segment;
                if (openSegment is null || name != openName)
                {
                    openSegment = new RunSegmentResult { Name = name, From = row.Time };
                    segments.Add(openSegment);
                    openName = name;
                }
                openSegment.Rows++;
                openSegment.Seconds = row.TestSeconds;
                openSegment.To = row.Time;
            }
            results.Segments = segments;
            return results;
        }

        private async Task ExportAsync(string why, string? runId)
        {
            try
            {
                // 出哪张表、用哪个模板，跟着“刚跑完的那条流程”的 FlowTableModel 走，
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

                // 2) 检测报告：只要抓到数据行就出（一行都没有的情况上面已 return）。
                //    报告表格（燃烧满 120 秒之后的行）可能就是 0 行：那几块留空照出，
                //    分段数据页与曲线另吃 fullRows（预热 ~ 样品段结束的全量行）。
                AverageModel? liveAvg = mode switch
                {
                    "cal" => _avgTemp,
                    "thermo" => _avgTemp,
                    "heatreport" => null,
                    _ => _avgMain
                };
                var tcAvg = liveAvg is { AvgReady: true } ? liveAvg.Averages : null;
                // 样品检测报告吃那份全程行（rawRows = 预热 → 样品段结束，回热流段 / 回温度段不记录落盘）。
                // 两条校准报告不涉及分段，results 传 null 保持原样。
                IReadOnlyList<SampleRowModel>? fullRows = null;
                // 结论值：样品测试这条线跑的时候一次算好，先写进 run.json 再出报告 —— 报告被删/没出成时，
                // 结果页重建只读这份 + raw.json 的行，不再从每秒行重算（2026-12-31 用户口径）。
                RunResults? results = null;
                if (mode == "sample")
                {
                    fullRows = rawRows;
                    results = BuildResults(why, tcAvg, rawRows);
                    AppHost.Current.Runs.AttachResults(results, runId);
                    _status.AppendLog($"报告全程行：{rawRows.Count} 行（预热 ~ 样品段结束）");
                }
                else if (mode == "cal" || mode == "thermo")
                {
                    // 热电偶校准报告：只有「实验前校准数据」那一块七路平均要写，值就是界面上冻结的那组
                    // （温度段燃烧满 120 秒后才算得出来），跑的时候顺手存进 results 交给报告，报告不再自己算。
                    // 校准不建试验实例，所以这份 results 不落 run.json。
                    results = new RunResults { ThermoAverage = tcAvg };
                    // 校准报告的「原始数据」页与两张曲线都从“点击开始”那一秒记起（用户 2026-12-31 口径），
                    // 所以把全过程行也传下去；表格里的均值仍按满 120 秒之后的报告行算。
                    fullRows = rawRows;
                }
                else if (mode == "heatreport")
                {
                    // 热流校准同样：数据页与曲线从点击开始就记、就画。
                    fullRows = rawRows;
                }
                var report = await Task.Run(() => ReportService.GenerateReport(
                    reportRows, _basic, BuildTestInfo(), mode, results, fullRows));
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

