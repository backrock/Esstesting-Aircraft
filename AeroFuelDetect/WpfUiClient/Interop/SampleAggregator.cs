// =============================================================================
// 秒级聚合 / 2 分钟均值 / 段内热流累计（原 CoreBridge.cs 的累加器部分，2026-12-14 拆出）
//
// 这里只有数字：帧累加、满 1 秒结算、段内进/出水均值、2 分钟 7 通道均值。
// 不写 VM、不写表格、不判流程——判段在 CoreBridge，写界面也在 CoreBridge。
// 这样聚合规则可以脱离界面单独验：喂 3~4 帧进去，第 1 秒的结果应当就是这些帧的平均。
// =============================================================================
using System;

namespace WpfAppUI.Interop
{
    internal sealed class SampleAggregator
    {
        private readonly double[] _sumT = new double[7];
        private int _sumN;
        private long _sumBaseTs;          // 当前这批样本的第一帧时间戳，用来判"跨满 1 秒"
        private long _nextBaseTs;         // 上一秒结算后的下一秒边界（= 上一批基准 + 1000）
        private long _lastSecondBaseTs;   // 刚结算那一秒的网格起点，表格“时间”列取它，行行精确 +1000 ms
                                          // 以前结算完把 _sumBaseTs 清 0、下一秒从"下一帧"重新起算，
                                          // 每行白丢 0~300 ms，累积下来变成 1.4~1.5 秒一行（102/104/105…）。
                                          // 现在守住 1 秒网格，行行 +1 秒。

        // 2 分钟平均值：每收一帧就把 T1..T7 各自累进本段累加器（T1 只加 T1、T2 只加 T2 …），
        // 与表格完全无关。段末用「Σ ÷ 帧数」结算，所以不需要回扫表格的 120 行。
        private readonly double[] _avgSumT = new double[7];
        private int _avgN;

        // 本段已结算的秒数 + 120 秒统计窗口（旧工程"前 120 秒累计"的口径）。
        // 窗口满 120 秒就结算并冻结，之后段的燃烧倒计时再长（可能 >120 s）也不改数。
        private int _segSeconds;
        private bool _avgWindowClosed;
        private bool _heatWindowClosed;
        private const int WindowSeconds = 120;
        private double _heatMeanIn;
        private double _heatMeanOut;

        // 1.1 版热流：本段累计 T8/T9（旧 SUMTH1/2、SUMTHB1/2）。
        // 段内秒数不再单独计数：分母就是帧数 _segAvgN，两个计数器同值只会变成冗余状态。
        private double _segSumIn;
        private double _segSumOut;
        private int _segAvgN;
        private int _heatNIn;
        private int _heatNOut;

        internal double LastWaterIn { get; private set; }
        internal double LastWaterOut { get; private set; }

        // 段末残余帧不再补行（2026-12-15 口径：表格只留整秒行），所以没有“还有未结算样本吗”的对外查询。

        /// <summary>刚结算那一秒的网格起点（表格“时间”列取它）。</summary>
        internal long LastSecondBaseTs => _lastSecondBaseTs;

        /// <summary>一帧进累加器：同时进秒累加器与 2 分钟累加器（一帧算一次，绝不做跨通道相加）。</summary>
        internal void AddFrame(double[] t7, long ts)
        {
            for (var i = 0; i < 7; i++)
            {
                _sumT[i] += t7[i];
                // 120 秒窗口结算后不再往平均值里加，燃烧继续但均值定版。
                if (!_avgWindowClosed) _avgSumT[i] += t7[i];
            }
            if (!_avgWindowClosed) _avgN++;
            if (_sumN == 0)
                _sumBaseTs = (_nextBaseTs > 0 && ts - _nextBaseTs < 1000) ? _nextBaseTs : ts;
            _sumN++;
        }

        /// <summary>这批样本跨满 1 秒就该结算一行。</summary>
        internal bool SecondDue(long ts) => _sumN > 0 && ts - _sumBaseTs >= 1000;

        /// <summary>取这一秒 T1~T7 的均值并清空秒累加器（帧数一并返回，便于行号与平均口径对齐）。</summary>
        internal bool TakeSecond(out double[] avg, out int frames)
        {
            if (_sumN <= 0)
            {
                avg = Array.Empty<double>();
                frames = 0;
                return false;
            }
            frames = _sumN;
            avg = new double[7];
            for (var i = 0; i < 7; i++) avg[i] = _sumT[i] / frames;
            _sumN = 0;
            Array.Clear(_sumT, 0, _sumT.Length);
            _lastSecondBaseTs = _sumBaseTs;
            // 下一秒边界 = 这一批的基准 + 1000，不再清 0 让下一帧重新起算。
            _nextBaseTs = _sumBaseTs + 1000;
            _sumBaseTs = 0;
            _segSeconds++;
            return true;
        }

        /// <summary>本段已经结算过多少秒（用来判 120 秒统计窗口）。</summary>
        internal int SegmentSeconds => _segSeconds;

        /// <summary>120 秒窗口是否已结算过（只关热电偶均值；进/出水有自己的一路窗口）。</summary>
        internal bool AverageClosed => _avgWindowClosed;

        /// <summary>进/出水那一路的 120 秒窗口是否已结算过。</summary>
        internal bool HeatClosed => _heatWindowClosed;

        /// <summary>关掉 120 秒窗口：热电偶平均值不再累加；进/出水不受影响（按整段算）。</summary>
        internal void CloseWindow() => _avgWindowClosed = true;

        /// <summary>段内满 120 秒结算进/出水：按本段前 120 秒的 T8/T9 求均值，之后不再累加。</summary>
        internal void CloseHeatWindow()
        {
            if (_heatWindowClosed || _segAvgN <= 0) return;
            _heatMeanIn = _heatNIn > 0 ? Math.Round(_segSumIn / _heatNIn, 1, MidpointRounding.AwayFromZero)
                                       : (LastWaterIn > 0 ? LastWaterIn : double.NaN);
            _heatMeanOut = _heatNOut > 0 ? Math.Round(_segSumOut / _heatNOut, 1, MidpointRounding.AwayFromZero)
                                         : (LastWaterOut > 0 ? LastWaterOut : double.NaN);
            _heatWindowClosed = true;
        }

        /// <summary>段末结算进/出水：满 120 秒的段已经定过值就不再算；不足 120 秒的段按实际段长结算。</summary>
        internal void FreezeHeat() => CloseHeatWindow();

        /// <summary>顶部进/出水：窗口没满时给“到目前为止的均值”，满 120 秒定值后固定不变。</summary>
        internal (double MeanIn, double MeanOut) HeatWindow
        {
            get
            {
                if (_heatWindowClosed) return (_heatMeanIn, _heatMeanOut);
                double meanIn = _heatNIn > 0 ? _segSumIn / _heatNIn : (LastWaterIn > 0 ? LastWaterIn : double.NaN);
                double meanOut = _heatNOut > 0 ? _segSumOut / _heatNOut : (LastWaterOut > 0 ? LastWaterOut : double.NaN);
                return (meanIn, meanOut);
            }
        }

        /// <summary>
        /// 顶部进水/出水：段内从第一秒起就累计 T8/T9，返回"到目前为止的段内均值"。
        /// 1.1 版是"计数过 120 秒才开始累加"，可校准段正好 120 秒时永远进不去，
        /// 顶部就一直是 0（表格列是瞬时值，所以会出现"表格有数、顶部为 0"）。
        /// 本秒读到 0 视为该路没刷上（换段/定位瞬间 PLC 那一拍没给温度），
        /// 显示沿用上一次有效值，不把顶部数字打成 0；真值本来就是 0 时保持 0。
        /// </summary>
        internal (double MeanIn, double MeanOut) AccumulateHeat(double t8, double t9)
        {
            if (_heatWindowClosed) return (_heatMeanIn, _heatMeanOut);
            if (WaterRule.Valid(t8)) { _segSumIn += t8; _heatNIn++; LastWaterIn = t8; }
            if (WaterRule.Valid(t9)) { _segSumOut += t9; _heatNOut++; LastWaterOut = t9; }
            _segAvgN++;
            // 平均热流速率按“整段”算：段内一直累计，给出的就是“到目前为止的整段均值”，
            // 段末 FreezeHeat() 把这个值定死，导出的整段数就是它。120 秒只用于热电偶均值，不关这一路。
            double meanIn = _heatNIn > 0 ? _segSumIn / _heatNIn : (WaterRule.Valid(LastWaterIn) ? LastWaterIn : double.NaN);
            double meanOut = _heatNOut > 0 ? _segSumOut / _heatNOut : (WaterRule.Valid(LastWaterOut) ? LastWaterOut : double.NaN);
            return (meanIn, meanOut);
        }

        /// <summary>段累加器结算成 7 个通道的平均值（Σ ÷ 帧数），不碰表格。</summary>
        internal bool TryAverage(out double[] avg, out int frames)
        {
            if (_avgN <= 0)
            {
                avg = Array.Empty<double>();
                frames = 0;
                return false;
            }
            frames = _avgN;
            avg = new double[7];
            for (var i = 0; i < 7; i++) avg[i] = _avgSumT[i] / frames;
            return true;
        }

        /// <summary>清空热电偶平均值的累加器（只在“开始试验”时调用；流程中途换段不清）。</summary>
        internal void ResetAverage()
        {
            _avgN = 0;
            Array.Clear(_avgSumT, 0, _avgSumT.Length);
            _avgWindowClosed = false;
        }

        /// <summary>清空秒累加器（段末把不满 1 秒的几帧写完后调用）。</summary>
        internal void ResetSecond()
        {
            _sumN = 0;
            Array.Clear(_sumT, 0, _sumT.Length);
            _sumBaseTs = 0;
            _nextBaseTs = 0;
        }

        /// <summary>
        /// 清空热流累计器（含 2 分钟均值与顶部进/出水），对应旧工程复位处把
        /// SUMTH1/2、SUMTHB1/2、TSTJS2/3、PJTH1/2 全清 0。
        /// </summary>
        /// <summary>
        /// 清空热流累计器（含顶部进/出水与本段的 120 秒窗口），对应旧工程复位处把
        /// SUMTH1/2、SUMTHB1/2、TSTJS2/3、PJTH1/2 全清 0。热电偶均值不在这里清。
        /// </summary>
        internal void ResetHeat()
        {
            _segSumIn = 0;
            _segSumOut = 0;
            _segAvgN = 0;
            _heatNIn = 0;
            _heatNOut = 0;
            LastWaterIn = 0;
            LastWaterOut = 0;
            _segSeconds = 0;
            _heatWindowClosed = false;
            _heatMeanIn = 0;
            _heatMeanOut = 0;
        }
    }
}
