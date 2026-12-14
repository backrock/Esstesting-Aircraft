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

        // 2 分钟平均值：每收一帧就把 T1..T7 各自累进本段累加器（T1 只加 T1、T2 只加 T2 …），
        // 与表格完全无关。段末用「Σ ÷ 帧数」结算，所以不需要回扫表格的 120 行。
        private readonly double[] _avgSumT = new double[7];
        private int _avgN;

        // 1.1 版热流：本段累计 T8/T9（旧 SUMTH1/2、SUMTHB1/2）。
        // 段内秒数不再单独计数：分母就是帧数 _segAvgN，两个计数器同值只会变成冗余状态。
        private double _segSumIn;
        private double _segSumOut;
        private int _segAvgN;

        internal double LastWaterIn { get; private set; }
        internal double LastWaterOut { get; private set; }

        internal bool HasSecond => _sumN > 0;
        internal bool HasAverage => _avgN > 0;

        /// <summary>一帧进累加器：同时进秒累加器与 2 分钟累加器（一帧算一次，绝不做跨通道相加）。</summary>
        internal void AddFrame(double[] t7, long ts)
        {
            for (var i = 0; i < 7; i++)
            {
                _sumT[i] += t7[i];
                _avgSumT[i] += t7[i];
            }
            _avgN++;
            if (_sumN == 0) _sumBaseTs = ts;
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
            _sumBaseTs = 0;
            return true;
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
            _segSumIn += t8;
            _segSumOut += t9;
            _segAvgN++;
            var meanIn = Math.Round(_segSumIn / _segAvgN, 1, MidpointRounding.AwayFromZero);
            var meanOut = Math.Round(_segSumOut / _segAvgN, 1, MidpointRounding.AwayFromZero);
            if (meanIn > 0) LastWaterIn = meanIn;
            if (meanOut > 0) LastWaterOut = meanOut;
            return (LastWaterIn, LastWaterOut);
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

        /// <summary>清空 2 分钟平均值的段累加器（换段 / 重新开始试验时调用）。</summary>
        internal void ResetAverage()
        {
            _avgN = 0;
            Array.Clear(_avgSumT, 0, _avgSumT.Length);
        }

        /// <summary>清空秒累加器（段末把不满 1 秒的几帧写完后调用）。</summary>
        internal void ResetSecond()
        {
            _sumN = 0;
            Array.Clear(_sumT, 0, _sumT.Length);
            _sumBaseTs = 0;
        }

        /// <summary>
        /// 清空热流累计器（含 2 分钟均值与顶部进/出水），对应旧工程复位处把
        /// SUMTH1/2、SUMTHB1/2、TSTJS2/3、PJTH1/2 全清 0。
        /// </summary>
        internal void ResetHeat()
        {
            _segSumIn = 0;
            _segSumOut = 0;
            _segAvgN = 0;
            LastWaterIn = 0;
            LastWaterOut = 0;
            ResetAverage();
        }
    }
}
