// =============================================================================
// AverageViewModel：两组“平均值”的显示与口径
//   1. 顶部「热电偶平均值℃」格子（旧 LabelW8）：
//      2026-12-28 起直接显示实时值——取最新一帧 2#~6# 五路的平均，与旁边七格同步刷新；
//      同时段末仍由 CoreBridge 的段累加器结算一份定版均值（SetComputedAverages / AvgFive），
//      报告与结果页取的是那一份，界面这一格不再等满 120 秒。
//   2. 表格每秒那一行用的「秒平均」（SetSecondAverages）：按 1 秒窗口对 T1~T7 求平均。
//
// 这里只做显示与口径，不扫表格、不累加；累加在 CoreBridge（每收一帧就累加一次）。
// 与实时值的联动：CaptureActive 由实时值那块持有，变 false 时秒平均回到 "--"。
//
// 七个通道做成数组 + 一份静态属性名表，不再为每个通道各写一个字段和一次 OnPropertyChanged；
// 两次喂值都用 Thermocouples 一个参数（原来 7 个 / 9 个）。
// =============================================================================
using System;
using System.ComponentModel;
using System.Globalization;
using WpfAppUI.Common;

namespace WpfAppUI.ViewModels
{
    public sealed class AverageViewModel : NotifyVm
    {
        private const int N = Thermocouples.Count;   // 7 路热电偶

        // 停采/复位时要刷新的属性名，事件里只读这一份，不再每次 new 数组。
        private static readonly string[] AllDisplayNames =
        {
            nameof(AvgT1Display), nameof(AvgT2Display), nameof(AvgT3Display),
            nameof(AvgT4Display), nameof(AvgT5Display), nameof(AvgT6Display), nameof(AvgT7Display),
            nameof(AvgFiveDisplay),
            nameof(SecAvgT1Display), nameof(SecAvgT2Display), nameof(SecAvgT3Display),
            nameof(SecAvgT4Display), nameof(SecAvgT5Display), nameof(SecAvgT6Display), nameof(SecAvgT7Display)
        };

        private static readonly string[] AvgReadinessNames =
        {
            nameof(AvgReady), nameof(AvgT1Display), nameof(AvgT2Display), nameof(AvgT3Display),
            nameof(AvgT4Display), nameof(AvgT5Display), nameof(AvgT6Display), nameof(AvgT7Display),
            nameof(AvgFiveDisplay)
        };

        private static readonly string[] SecAvgNames =
        {
            nameof(SecAvgT1Display), nameof(SecAvgT2Display), nameof(SecAvgT3Display),
            nameof(SecAvgT4Display), nameof(SecAvgT5Display), nameof(SecAvgT6Display), nameof(SecAvgT7Display)
        };

        private readonly LiveValuesViewModel _live;
        private readonly Action _resetAccumulators;
        private readonly Action<string> _log;

        public AverageViewModel(LiveValuesViewModel live, Action resetAccumulators, Action<string> log)
        {
            _live = live;
            _resetAccumulators = resetAccumulators;
            _log = log;
            // 停采/复位时两组平均值都要回到 "--"，由实时值那块的变化触发。
            live.PropertyChanged += OnLiveChanged;
        }

        private void OnLiveChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                // 顶部「热电偶平均值」自 2026-12-28 起显示实时值（2#~6# 平均），
                // 所以这五路里任何一路变化、或 PLC 通断状态变化，都要重算这一格。
                case nameof(LiveValuesViewModel.T2):
                case nameof(LiveValuesViewModel.T3):
                case nameof(LiveValuesViewModel.T4):
                case nameof(LiveValuesViewModel.T5):
                case nameof(LiveValuesViewModel.T6):
                case nameof(LiveValuesViewModel.PlcOk):
                    OnPropertyChanged(nameof(AvgFiveDisplay));
                    return;

                case nameof(LiveValuesViewModel.CaptureActive):
                    if (!_live.CaptureActive) _secAvgSet = false;
                    Raise(AllDisplayNames);
                    return;

                default:
                    return;
            }
        }

        private void Raise(string[] names)
        {
            foreach (var n in names) OnPropertyChanged(n);
        }

        

        // ---- 1. 顶部「每个热电偶温度平均值」：段累加器结算后推过来，定版后不再变 ----
        // 旧 Form1D 第二行口径：试验开始 120 s 后按采集行累计（CoreBridge 侧累加），
        // AvgFive 即旧 LabelW8（T2..T6 五个平均）。
        private readonly double[] _avg = new double[N];
        private bool _avgFrozen;
        private bool _avgReady;

        public double AvgFive { get; private set; }

        /// <summary>本段是否已经有可用的平均值（有数据才显示，段结束后保持显示）。</summary>
        public bool AvgReady => _avgReady;

        /// <summary>
        /// 顶部「热电偶平均值」：数值由 CoreBridge 的段累加器（每收一帧就各自累加）结算后推过来，
        /// 本方法只负责显示，不再回扫表格。7 个通道各自成均值，AVG 取 T2~T6 五个的平均。
        /// n = 本段实际累到多少帧（300 ms 一帧）。freeze=true 表示段已结束，此后显示定版不再变。
        /// </summary>
        public void SetComputedAverages(Thermocouples tc, int n, bool freeze)
        {
            if (n <= 0) return;
            // 一旦定版（本段 2 分钟结算过），两个页面都不再改，一直到流程结束 / 下一次「开始试验」。
            if (_avgFrozen) return;

            var changed = false;
            for (var i = 0; i < N; i++)
            {
                var v = tc[i];
                if (_avg[i] == v) continue;
                _avg[i] = v;
                changed = true;
            }
            var five = tc.Mean2To6;
            if (AvgFive != five) { AvgFive = five; changed = true; }

            SetAvgReady(true);
            if (changed) Raise(AvgReadinessNames);

            if (freeze && !_avgFrozen)
            {
                _avgFrozen = true;   // 热电偶段 2 分钟平均值定版
                _log($"热电偶 2 分钟平均值已定版：累加 {n} 次。");
            }
        }

        /// <summary>倒计时是否已归零（由 CoreBridge 每帧按第 5 步 StepElapsedMs/StepWaitMs 写入）。</summary>
        public bool AvgCountDownDone { get; set; }

        /// <summary>七路定版均值的快照（报告用，T1..T7 顺序）。给一份副本，避免报告线程与 UI 抢同一份数组。</summary>
        public double[] Averages => (double[])_avg.Clone();

        private void SetAvgReady(bool ready)
        {
            if (_avgReady == ready) return;
            _avgReady = ready;
            Raise(AvgReadinessNames);
        }

        /// <summary>重新开始一次试验时把平均值彻底清掉（连同冻结标志），回到 "--"。</summary>
        public void ResetAverages()
        {
            _avgFrozen = false;
            AvgCountDownDone = false;
            _resetAccumulators();      // 段累加器也归零，新一轮从 0 帧开始累
            Array.Clear(_avg);
            AvgFive = 0;
            SetAvgReady(false);
        }

        // ---- 2. 表格每秒那一行用的秒平均：按 1 秒窗口对 T1~T7 求平均 ----
        private readonly double[] _sec = new double[N];
        private bool _secAvgSet;

        public void SetSecondAverages(Thermocouples tc)
        {
            var changed = false;
            for (var i = 0; i < N; i++)
            {
                var v = tc[i];
                if (_sec[i] == v) continue;
                _sec[i] = v;
                changed = true;
            }
            _secAvgSet = true;
            if (changed) Raise(SecAvgNames);
        }

        private string SecText(int i) => _live.CaptureActive && _secAvgSet ? Nums.Temp(_sec[i]) : Nums.Empty;

        // 绑定路径保持不变（XAML 里绑的是这些名字）。
        public string AvgT1Display => _avgReady ? Nums.Temp(_avg[0]) : Nums.Empty;
        public string AvgT2Display => _avgReady ? Nums.Temp(_avg[1]) : Nums.Empty;
        public string AvgT3Display => _avgReady ? Nums.Temp(_avg[2]) : Nums.Empty;
        public string AvgT4Display => _avgReady ? Nums.Temp(_avg[3]) : Nums.Empty;
        public string AvgT5Display => _avgReady ? Nums.Temp(_avg[4]) : Nums.Empty;
        public string AvgT6Display => _avgReady ? Nums.Temp(_avg[5]) : Nums.Empty;
        public string AvgT7Display => _avgReady ? Nums.Temp(_avg[6]) : Nums.Empty;

        /// <summary>
        /// 顶部「热电偶平均值」格子：2026-12-28 起直接显示实时值（用户口径“就给实时的”），
        /// 取最新一帧 2#~6# 五路平均，与报告 AVG 同一个通道口径（旧 LabelW8），
        /// 不再等温度段燃烧满 120 秒结算。段末结算值仍留在 AvgFive 里，报告/结果页照旧取它。
        /// 显示规则与旁边七格一致：PLC 没应答就 "--"，不拿上一拍的旧值凑数。
        /// </summary>
        public string AvgFiveDisplay => _live.PlcOk ? Nums.Temp(LiveMean2To6) : Nums.Empty;

        /// <summary>最新一帧 2#~6# 的实时平均值（报告 AVG 用的就是这五路，1#、7# 不参与）。</summary>
        private double LiveMean2To6 => (_live.T2 + _live.T3 + _live.T4 + _live.T5 + _live.T6) / 5.0;

        public string SecAvgT1Display => SecText(0);
        public string SecAvgT2Display => SecText(1);
        public string SecAvgT3Display => SecText(2);
        public string SecAvgT4Display => SecText(3);
        public string SecAvgT5Display => SecText(4);
        public string SecAvgT6Display => SecText(5);
        public string SecAvgT7Display => SecText(6);
    }
}
