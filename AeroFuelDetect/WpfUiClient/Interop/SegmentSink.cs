// =============================================================================
// 段累加器（2026-12-14 v5，从 CoreBridge 搬出来）
//
// 谁在调用：流程的“后台事务”（SampleTestWork / ThermoCalWork），在它那一拍里
// 从 FrameRing 取帧、喂进来。UI 线程一次都不碰它。
//
// 它只做数字：一帧进 SampleAggregator → 满 1 秒出一行 → （仅温度段）满 120 秒结算热电偶均值 →
// 段结束只做定版：进/出水按段内窗口定值；不补不满一秒的残余行（表格只留整秒行）；
// 热电偶平均值不满 120 秒不出（短段保持 --，见 EndSegment 注释）。
// 口径由流程给：BeginSegment 的 thermoAverage 决定这一段算不算热电偶均值，本类不自作判断。
// 结果全部打包成 FlowRowPacket / FlowAvgPacket 交回调用方，由调用方扔进队列给界面。
// =============================================================================
using System;
using System.Collections.Generic;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Interop
{
    internal sealed class SegmentSink
    {
        /// <summary>秒级聚合器（数字全在它里面）：T1~T7 秒均值、120 秒热电偶均值、段内进/出水累计。</summary>
        private readonly SampleAggregator _agg = new();
        /// <summary>热容取值（W / ℃）：由调用方给，用来把“出水−进水”换算成热流速率。</summary>
        private readonly Func<double> _heatCapacity;
        /// <summary>给 aggregator 传帧用的临时 7 元素数组（T1~T7），复用避免每帧新建。</summary>
        private readonly double[] _t7 = new double[7];
        /// <summary>上一帧的时间戳（ms）：用来丢弃重复/倒退的帧，保证累加只往前走。</summary>
        private long _lastTs;
        /// <summary>本段是否要算热电偶平均值：只有温度段是 true（每流程只算一次）。</summary>
        private bool _thermoAverage;

        /// <summary>
        /// 受热面积 A（m²），铜管外表面：A = π·D·L
        ///   D = 0.0127 m（外径 12.70 mm，壁厚 0.8 mm，内径 11.10 mm）
        ///   L = 0.380 m（管长 380 mm）
        ///   A = π × 0.0127 × 0.380 = 0.0151613 m²
        /// 热通量 q[W/m²] = Q / A，界面按 kW/m² 显示。
        /// </summary>
        private const double kHeatAreaM2 = 0.0151613;

        /// <summary>当前段名（"温度段"/"热流段"/"样品段"…）；null 表示不在任何段里。</summary>
        internal string? Segment { get; private set; }
        internal bool Active => Segment is not null;

        internal SegmentSink(Func<double> heatCapacity)
        {
            _heatCapacity = heatCapacity;
        }

        /// <summary>只清 120 秒均值（操作员按复位时用），段内进/出水与秒网格不动。</summary>
        internal void ResetAverage() => _agg.ResetAverage();

        /// <summary>一次“开始试验”的起点：热电偶均值与进/出水累加器都归零（流程中途不再清）。</summary>
        internal void ResetForNewRun()
        {
            _agg.ResetAverage();
            _agg.ResetHeat();
        }

        /// <summary>进入试验段：清空全部累加器（与旧工程复位处一致），从这一帧起算。
        /// thermoAverage=true 表示这一段要算热电偶平均值（只有温度段给 true，每流程只算一次）。</summary>
        internal void BeginSegment(string segment, bool thermoAverage)
        {
            Segment = segment;
            _thermoAverage = thermoAverage;
            _lastTs = 0;
            _agg.ResetHeat();
        }

        /// <summary>喂一帧。返回本次是否产出内容（行/均值由调用方给出的列表接收）。</summary>
        internal bool Feed(SampleFrame f, long elapsedMs,
                           List<FlowRowPacket> rows, List<FlowAvgPacket> avgs,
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
        /// 段结束：只做“定版”，不往表格里补行，也不结算热电偶平均值。
        ///
        /// 口径（操作员 2026-12-15 定，两版）：
        ///   ① 表格只留满 1 秒的行，段末不满 1 秒的帧直接丢弃（ResetSecond 清空）；
        ///   ② 热电偶平均值<b>必须满 120 秒才出</b>，段不足 120 秒一律不出、界面保持 --。
        ///      所以这里不兜底结算，收段时手里没帧也不补行，本方法不接收均值出口。
        ///
        /// 还做的一件事：进/出水按段内窗口定值，并把最后一条**已经出过的**行的顶部三列改成这个定值。
        /// </summary>
        /// <param name="rows">本次段内已经结算出来的整秒行；只用来覆写最后一行的顶部三列，不新增行</param>
        internal void EndSegment(List<FlowRowPacket> rows)
        {
            if (!Active) return;
            // 进/出水窗口定版：满 120 秒的段早已定过，这里只对短段生效（按实际段长算）。
            _agg.FreezeHeat();

            var heat = _agg.HeatWindow;
            if (double.IsFinite(heat.MeanIn) && double.IsFinite(heat.MeanOut) && rows.Count > 0)
            {
                var last = rows[rows.Count - 1];
                rows[rows.Count - 1] = new FlowRowPacket(last.Time,
                    last.T1, last.T2, last.T3, last.T4, last.T5, last.T6, last.T7,
                    last.WaterIn, last.WaterOut, last.WaterRate, last.HeatRate, last.HeatFlux,
                    last.Pressure, last.FluidTemp, last.Flow, last.TestSeconds,
                    heat.MeanIn, heat.MeanOut, _heatCapacity() * (heat.MeanOut - heat.MeanIn));
            }

            // 热电偶平均值不在这里结算：不满 120 秒就是没有值（界面保持 --），
            // 满 120 秒的那一次已经在 EmitSecond 里结过并冻结了。
            Segment = null;
            // 段末残余帧（不满 1 秒的那几帧）按口径丢弃，这里把秒累加器清干净，
            // 否则它们会跟着下一段的第一秒一起被平均进去。
            _agg.ResetSecond();
            // 热电偶均值的累加状态不在这里清：一个流程只算一次，只在“开始试验”时归零，
            // 否则换段时会把已经结算过的平均值又清回 "--"。
        }

        /// <summary>
        /// 算完这一秒：出表格一行 + 更新顶部三格 + （仅温度段）满 120 秒时结算一次热电偶平均值。
        /// 只在有真实帧时被调用（Feed 满 1 秒那一刻），不再有“收段补行、手上没帧”的调用。
        /// </summary>
        /// <param name="f">刚满这一秒的那一帧：压力/流体温度/流量/水流速率用它，作为本行的时间点</param>
        /// <param name="elapsedMs">本段已运行的毫秒数，换算成表格“测试秒数”列</param>
        private void EmitSecond(SampleFrame f, long elapsedMs,
                                List<FlowRowPacket> rows, List<FlowAvgPacket> avgs,
                                List<FlowNotePacket> notes)
        {
            if (!_agg.TakeSecond(out var avg, out _)) return;
            // 表格“时间”列：取这一秒网格的起点（上一秒起点 + 1 秒），保证行行相差整整 1 秒。
            var when = DateTimeOffset.FromUnixTimeMilliseconds(_agg.LastSecondBaseTs).LocalDateTime;

            // 本行的时间点取这一帧的进水/出水瞬时值；顶部进/出水是段内累计均值（前 120 秒，段短按段长）。
            var t8 = f.T8;
            var t9 = f.T9;
            var (meanIn, meanOut) = _agg.AccumulateHeat(t8, t9);
            var topHeat = double.IsFinite(meanIn) && double.IsFinite(meanOut)
                ? _heatCapacity() * (meanOut - meanIn) : double.NaN;

            double pressure = f.Pressure;
            double fluidTemp = f.FluidTemp;
            double flow = f.Flow;
            double waterRate = f.WaterRate;

            // ------------------------------------------------------------------
            // 热流速率 Q 与热通量 q（口径：标准 6.2.4 传热装置 Q = ṁ·C·ΔT）
            //
            // 热流速率（W）：旧工程 SCANSHUC18 口径，把流量折成固定常数
            //     Q[W] = SCANSHUC18 × (T9 − T8) = 227 × ΔT，ΔT = 出水温度 − 进水温度
            //     227 W/℃ 等价于 ṁC = 0.0542 kg/s ≈ 3.25 L/min 的水
            //     （ρ = 998.98 kg/m³、C = 4.189 kJ/(kg·℃)）
            //
            // 热通量（kW/m²）：面积按铜管外表面
            //     q[kW/m²] = Q / A / 1000，A = π·D·L = π × 0.0127 × 0.380 = 0.0151613 m²
            //     ⇒ q[kW/m²] = 227 × ΔT / 15.161 ≈ 14.973 × ΔT
            //     例：ΔT = 41 ℃ → q ≈ 614 kW/m²
            //
            // 进水/出水任一读到 0：说明这一拍 PLC 没给温度（换段、定位瞬间），
            // 不算，宁可出 "--"，也不出 227×(0−19) = −4313 W 这种假数。
            // ------------------------------------------------------------------
            double heatRate = double.NaN;
            double heatFlux = double.NaN;
            if (WaterRule.Valid(t8) && WaterRule.Valid(t9))   // 0 是假值，口径见 Interop\PlcCoord.cs
            {
                heatRate = _heatCapacity() * (t9 - t8);
                heatFlux = heatRate / (kHeatAreaM2 * 1000.0);
            }

            rows.Add(new FlowRowPacket(when,
                avg[0], avg[1], avg[2], avg[3], avg[4], avg[5], avg[6],
                t8, t9, waterRate,
                heatRate, heatFlux,
                pressure, fluidTemp, flow,
                (int)(elapsedMs / 1000), meanIn, meanOut, topHeat));

            // 进/出水和平均热流速率：每个试验段都按“前 120 秒”结算一次，段不足 120 秒时在段末结算。
            if (!_agg.HeatClosed && _agg.SegmentSeconds >= 120) _agg.CloseHeatWindow();

            // 只有标了“算热电偶均值”的段（温度段）满 120 秒才结算，每流程只算一次；
            // 样品段、回热流段、回温度段照常出表格行，不出均值、不定版。
            if (_thermoAverage && _agg.SegmentSeconds >= 120 && !_agg.AverageClosed)
            {
                if (_agg.TryAverage(out var v, out var n))
                {
                    avgs.Add(new FlowAvgPacket(v[0], v[1], v[2], v[3], v[4], v[5], v[6], n, true));
                    notes.Add(new FlowNotePacket(
                        $"温度段满 120 秒，热电偶平均值结算：累加 {n} 帧，" +
                        $"1#={v[0]:F1} 2#={v[1]:F1} 3#={v[2]:F1} 4#={v[3]:F1} " +
                        $"5#={v[4]:F1} 6#={v[5]:F1} 7#={v[6]:F1} ℃", false));
                }
                _agg.CloseWindow();
            }
        }
    }
}
