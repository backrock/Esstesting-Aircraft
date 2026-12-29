// =============================================================================
// 秒级聚合 / 2 分钟均值 / 段内热流累计（原 BridgeService.cs 的累加器部分，2026-12-14 拆出）
//
// 这里只有数字：帧累加、满 1 秒结算、段内进/出水均值、2 分钟 7 通道均值。
// 不写 VM、不写表格、不判流程——判段在 BridgeService，写界面也在 BridgeService。
// 这样聚合规则可以脱离界面单独验：喂 3~4 帧进去，第 1 秒的结果应当就是这些帧的平均。
// =============================================================================
using System;

namespace WpfAppUI.Services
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

        // 热电偶平均值（报告「实验前校准数据」）：只吃“本段燃烧满 120 秒之后”的秒均值，
        // 由 SegmentService 在结算每一秒时调 AddSecondAverage 逐行喂进来（T1 只加 T1、T2 只加 T2 …），
        // 帧数按行加权累加，段末用「Σ ÷ 帧数」结算。120 秒之前的帧一律不进这里。
        private readonly double[] _avgSumT = new double[7];
        private int _avgN;

        /// <summary>本段已结算的秒数：判“燃烧满 120 秒才进报告表格”，也判“从第 120 行起才累加热电偶均值”。</summary>
        private int _segSeconds;

        // 段末残余帧不再补行（2026-12-15 口径：表格只留整秒行），所以没有“还有未结算样本吗”的对外查询。

        /// <summary>刚结算那一秒的网格起点（表格“时间”列取它）。</summary>
        internal long LastSecondBaseTs => _lastSecondBaseTs;

        /// <summary>一帧进秒累加器。热电偶均值不在这里累加：它只认满 120 秒之后的秒均值（见 AddSecondAverage）。</summary>
        internal void AddFrame(double[] t7, long ts)
        {
            for (var i = 0; i < 7; i++)
            {
                _sumT[i] += t7[i];
            }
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

        /// <summary>本段已经结算过多少秒（判“燃烧满 120 秒才进报告表格”）。</summary>
        internal int SegmentSeconds => _segSeconds;

        /// <summary>
        /// 把一行秒均值按帧数加权累进热电偶均值累加器（只有满 120 秒之后的行才该进来，
        /// 判断在 SegmentService 那一侧做，这里只认数）。
        /// </summary>
        internal void AddSecondAverage(double[] avg7, int frames)
        {
            if (frames <= 0) return;
            for (var i = 0; i < 7; i++) _avgSumT[i] += avg7[i] * frames;
            _avgN += frames;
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

        /// <summary>清空热电偶平均值的累加器（只在“开始试验”和“换段”时调用）。</summary>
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
            _nextBaseTs = 0;
        }

        /// <summary>
        /// 换段时清段内计数（段内秒数从 0 起），并清热电偶均值累加器：
        /// 均值只认温度段满 120 秒之后的行，别的段的秒均值不能留到下一次结算。
        /// </summary>
        internal void ResetHeat()
        {
            _segSeconds = 0;
            ResetAverage();
        }
    }
}
