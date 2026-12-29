// =============================================================================
// 段累加器（2026-12-14 v5，从 BridgeService 搬出来）
//
// 谁在调用：流程的“后台事务”（SampleTestWork / ThermoCalWork），在它那一拍里
// 从 FrameRingService 取帧、喂进来。UI 线程一次都不碰它。
//
// 它只做数字：一帧进 SampleAggregator → 满 1 秒出一行 → （仅温度段）从第 120 行起把秒均值累进
// 热电偶均值累加器，段末结算一次 → 段结束只做定版：进/出水按段内窗口定值；不补不满一秒的残余行
// （表格只留整秒行）；热电偶平均值不满 120 秒不出（短段保持 --，见 EndSegment 注释）。
// 口径由流程给：BeginSegment 的 thermoAverage 决定这一段算不算热电偶均值，本类不自作判断。
// 结果全部打包成 FlowRowPacketModel / FlowAvgPacketModel 交回调用方，由调用方扔进队列给界面。
// =============================================================================
using System;
using System.Collections.Generic;
using WpfAppUI.Model;

namespace WpfAppUI.Services
{
    internal sealed class SegmentService
    {
        /// <summary>秒级聚合器（数字全在它里面）：T1~T7 秒均值、120 秒热电偶均值、段内进/出水累计。</summary>
        private readonly SampleAggregator _agg = new();
        /// <summary>给 aggregator 传帧用的临时 7 元素数组（T1~T7），复用避免每帧新建。</summary>
        private readonly double[] _t7 = new double[7];
        /// <summary>上一帧的时间戳（ms）：用来丢弃重复/倒退的帧，保证累加只往前走。</summary>
        private long _lastTs;
        /// <summary>本段是否要算热电偶平均值：只有温度段是 true（每流程只算一次）。</summary>
        private bool _thermoAverage;
        /// <summary>本段的行要不要进报告表格：只有样品段给 true（报告只吃样品段那批）。</summary>
        private bool _reportSegment;
        /// <summary>报告表的“测试秒数”：只有燃烧满 120 秒之后的行才计数，从 1 起。</summary>
        private int _reportSeconds;
        /// <summary>本轮报告不完整的原因（该出均值 / 该进报告的段没满 120 秒）：有值试验判异常。</summary>
        internal string? IncompleteReason { get; private set; }

        /// <summary>报告表格的门槛：本段燃烧满这么多秒，从下一秒起才进报告（口径 120 s）。</summary>
        internal const int MinReportSeconds = 120;

        /// <summary>当前段名（"温度段"/"热流段"/"样品段"…）；null 表示不在任何段里。</summary>
        internal string? Segment { get; private set; }
        internal bool Active => Segment is not null;

        /// <summary>只清 120 秒均值（操作员按复位时用），段内进/出水与秒网格不动。</summary>
        internal void ResetAverage() => _agg.ResetAverage();

        /// <summary>一次“开始试验”的起点：热电偶均值与进/出水累加器都归零（流程中途不再清）。</summary>
        internal void ResetForNewRun()
        {
            IncompleteReason = null;
            _agg.ResetAverage();
            _agg.ResetHeat();
        }

        /// <summary>进入试验段：清空段内计数（与旧工程复位处一致），从这一帧起算。
        /// thermoAverage=true 表示这一段要算热电偶平均值（只有第一次温度段给 true，每流程只算一次）。
        /// report=true 表示这一段的行可以进报告表格（只有样品段给 true，其余段只落盘、不进报告）。</summary>
        internal void BeginSegment(string segment, bool thermoAverage, bool report = false)
        {
            Segment = segment;
            _thermoAverage = thermoAverage;
            _reportSegment = report;
            _lastTs = 0;
            _reportSeconds = 0;      // 报告表的“测试秒数”从 1 起，每段重新数
            _agg.ResetHeat();
        }

        /// <summary>喂一帧。返回本次是否产出内容（行/均值由调用方给出的列表接收）。</summary>
        internal bool Feed(SampleFrameModel f, long elapsedMs,
                           List<FlowRowPacketModel> rows, List<FlowAvgPacketModel> avgs,
                           List<FlowNotePacket> notes)
        {
            if (!Active || !f.PlcOk || f.TsMs <= _lastTs) return false;
            _lastTs = f.TsMs;
            _t7[0] = f.T1; _t7[1] = f.T2; _t7[2] = f.T3; _t7[3] = f.T4;
            _t7[4] = f.T5; _t7[5] = f.T6; _t7[6] = f.T7;
            _agg.AddFrame(_t7, f.TsMs);

            if (!_agg.SecondDue(f.TsMs)) return false;
            EmitSecond(f, elapsedMs, rows, avgs, notes);
            return true;
        }

        /// <summary>
        /// 段结束（燃烧倒计时完 / 手停）：热电偶平均值到这里结算一次（只算满 120 秒之后那些行）。
        /// 口径（用户 2026-12-28 定）：本段结算秒数满 120 秒才出值——120 秒之前的帧不进累加器，
        /// 从第 120 行起每一秒的秒均值都按帧数加权累进，段末 Σ÷帧数结算；不足 120 秒一律不出，
        /// 界面七个格子与 AVG 保持 "--"、报告对应项留空，不拿短段数据凑一个“半段均值”。
        /// 段末不满 1 秒的帧照旧丢弃。
        /// </summary>
        internal void EndSegment(List<FlowAvgPacketModel> avgs, List<FlowNotePacket> notes)
        {
            if (!Active) return;

            var secs = _agg.SegmentSeconds;      // 本段结算秒数（不满 120 秒的段一律按“报告不完整”记）
            var seg = Segment;

            if (_thermoAverage)
            {
                if (secs >= MinReportSeconds && _agg.TryAverage(out var v, out var n))
                {
                    // 七路均值打包成一份 Thermocouples，不再 7 个实参一路搬。
                    avgs.Add(new FlowAvgPacketModel(
                        new Thermocouples(v[0], v[1], v[2], v[3], v[4], v[5], v[6]), n, true));
                    notes.Add(new FlowNotePacket(
                        $"燃烧结束（倒计时完 / 手停），热电偶平均值结算：满 {MinReportSeconds} 秒之后共累加 {n} 帧，" +
                        $"1#={v[0]:F1} 2#={v[1]:F1} 3#={v[2]:F1} 4#={v[3]:F1} " +
                        $"5#={v[4]:F1} 6#={v[5]:F1} 7#={v[6]:F1} ℃", false));
                }
                else
                {
                    IncompleteReason = $"「{seg}」燃烧 {secs} 秒，不足 {MinReportSeconds} 秒：实验前校准数据缺失（报告不完整）";
                    notes.Add(new FlowNotePacket(
                        $"本段燃烧 {secs} 秒，不足 {MinReportSeconds} 秒：不出热电偶平均值（界面保持 --，报告该项留空，本轮试验判异常）。", false));
                }
            }
            else if (_reportSegment && secs < MinReportSeconds)
            {
                // 样品段不满 120 秒：一行都没进报告表格，报告没有数据 → 报告不完整，本轮判异常。
                IncompleteReason = $"「{seg}」燃烧 {secs} 秒，不足 {MinReportSeconds} 秒：报告表格没有数据（报告不完整）";
                notes.Add(new FlowNotePacket(
                    $"本段燃烧 {secs} 秒，不足 {MinReportSeconds} 秒：报告表格没有数据（本轮试验判异常）。", false));
            }

            Segment = null;
            // 段末残余帧（不满 1 秒的那几帧）按口径丢弃，这里把秒累加器清干净。
            _agg.ResetSecond();
        }

        /// <summary>
        /// 算完这一秒：出表格一行 + 更新顶部三格 + （仅温度段）第 120 行起把这一秒的七路均值累进
        /// 热电偶均值累加器（段末才结算成平均值）。
        /// 只在有真实帧时被调用（Feed 满 1 秒那一刻），不再有“收段补行、手上没帧”的调用。
        /// </summary>
        /// <param name="f">刚满这一秒的那一帧：压力/流体温度/流量/水流速率用它，作为本行的时间点</param>
        /// <param name="elapsedMs">本段已运行的毫秒数，换算成表格“测试秒数”列</param>
        private void EmitSecond(SampleFrameModel f, long elapsedMs,
                                List<FlowRowPacketModel> rows, List<FlowAvgPacketModel> avgs,
                                List<FlowNotePacket> notes)
        {
            if (!_agg.TakeSecond(out var avg, out var frames)) return;
            // 表格“时间”列：取这一秒网格的起点（上一秒起点 + 1 秒），保证行行相差整整 1 秒。
            var when = DateTimeOffset.FromUnixTimeMilliseconds(_agg.LastSecondBaseTs).LocalDateTime;

            // 本行取这一帧的瞬时值；顶部三格也用同一组数（全程实时，不再有段内均值）。
            var waterIn = f.WaterIn;
            var waterOut = f.WaterOut;
            var waterRate = f.WaterRate;

            double pressure = f.Pressure;
            double fluidTemp = f.FluidTemp;
            double flow = f.Flow;

            // ------------------------------------------------------------------
            // 热流速率 Q 与热通量 q（口径：标准 6.2.4 传热装置 Q = ṁ·C·ΔT，
            // 2026-12-18 起一律用真实水流量，不再用固定热容 SCANSHUC18）：
            //     Q[W] = ρ·C·V̇·(出水 − 进水) ≈ 69.745 × V̇[L/min] × ΔT
            //     q[kW/m²] = Q / A / 1000，A = 0.0151613 m²（铜管外表面）
            // 实现只在 Interop\HeatCalcService.cs 一处，顶部实时格与表格瞬时值都调它。
            //
            // 进水/出水任一读到 0、水流量读到 0：说明这一拍没给真值（换段、定位瞬间），
            // 不算，宁可出 "--"，也不出 (0−19) 这种假数。
            // ------------------------------------------------------------------
            var heatRate = HeatCalcService.Watts(waterRate, waterIn, waterOut);
            var heatFlux = HeatCalcService.FluxKwM2(heatRate);

            // 报告表格的口径：只有样品段的行、且本段燃烧满 120 秒之后才进报告（第 120 行起，测试秒数从 1 起）。
            var inReport = _reportSegment && _agg.SegmentSeconds >= MinReportSeconds;
            var testSeconds = inReport ? ++_reportSeconds : _agg.SegmentSeconds;

            // 热电偶平均值：只认“燃烧满 120 秒之后”的行（本秒已结算到第 120 行及以后），
            // 把这一秒的七路均值按本秒帧数加权累进，段末 EndSegment 再 Σ÷帧数结算。
            if (_thermoAverage && _agg.SegmentSeconds >= MinReportSeconds)
                _agg.AddSecondAverage(avg, frames);

            rows.Add(new FlowRowPacketModel(when,
                new Thermocouples(avg[0], avg[1], avg[2], avg[3], avg[4], avg[5], avg[6]),
                waterIn, waterOut, waterRate,
                heatRate, heatFlux,
                pressure, fluidTemp, flow,
                testSeconds, inReport, Segment ?? ""));
        }
    }
}
