// =============================================================================
// AverageViewModel：两组“平均值”的显示与口径
//   1. 顶部「每个热电偶温度平均值℃」（旧 LabelW3..W8）：
//      试验到位 120 s 后按采集行累计，由 CoreBridge 的段累加器结算后推过来（SetComputedAverages）；
//      AVG = T2..T6 五个的平均（旧 LabelW8）。段结束后 freeze，此后定版不再变。
//   2. 表格每秒那一行用的「秒平均」（SetSecondAverages）：按 1 秒窗口对 T1~T7 求平均。
//
// 这里只做显示与口径，不扫表格、不累加；累加在 CoreBridge（每收一帧就累加一次）。
// 与实时值的联动：CaptureActive 由实时值那块持有，变 false 时秒平均回到 "--"。
// =============================================================================
using System;
using System.ComponentModel;
using System.Globalization;

namespace WpfAppUI.ViewModels
{
    public sealed class AverageViewModel : NotifyVm
    {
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
            if (e.PropertyName != nameof(LiveValuesViewModel.CaptureActive)) return;
            if (!_live.CaptureActive) _secAvgSet = false;
            foreach (var n in new[]
                     {
                         nameof(AvgT1Display), nameof(AvgT2Display), nameof(AvgT3Display),
                         nameof(AvgT4Display), nameof(AvgT5Display), nameof(AvgT6Display), nameof(AvgT7Display),
                         nameof(AvgFiveDisplay),
                         nameof(SecAvgT1Display), nameof(SecAvgT2Display), nameof(SecAvgT3Display),
                         nameof(SecAvgT4Display), nameof(SecAvgT5Display), nameof(SecAvgT6Display), nameof(SecAvgT7Display)
                     })
            {
                OnPropertyChanged(n);
            }
        }

        // 旧 Form1D 第二行「每个热电偶温度平均值℃」：试验开始 120 s 后按采集行累计，
        // 与旧工程跳过前 120 s 再累加的口径一致；AvgFive 即旧 LabelW8（T2..T6 五个平均）。
        private double _avgT1; public double AvgT1 { get => _avgT1; private set { if (Set(ref _avgT1, value)) OnPropertyChanged(nameof(AvgT1Display)); } }
        private double _avgT2; public double AvgT2 { get => _avgT2; private set { if (Set(ref _avgT2, value)) OnPropertyChanged(nameof(AvgT2Display)); } }
        private double _avgT3; public double AvgT3 { get => _avgT3; private set { if (Set(ref _avgT3, value)) OnPropertyChanged(nameof(AvgT3Display)); } }
        private double _avgT4; public double AvgT4 { get => _avgT4; private set { if (Set(ref _avgT4, value)) OnPropertyChanged(nameof(AvgT4Display)); } }
        private double _avgT5; public double AvgT5 { get => _avgT5; private set { if (Set(ref _avgT5, value)) OnPropertyChanged(nameof(AvgT5Display)); } }
        private double _avgT6; public double AvgT6 { get => _avgT6; private set { if (Set(ref _avgT6, value)) OnPropertyChanged(nameof(AvgT6Display)); } }
        private double _avgT7; public double AvgT7 { get => _avgT7; private set { if (Set(ref _avgT7, value)) OnPropertyChanged(nameof(AvgT7Display)); } }
        private double _avgFive; public double AvgFive { get => _avgFive; private set => Set(ref _avgFive, value); }

        // 第二行“每个热电偶温度平均值”：按 1 秒窗口对 T1~T7 分别求平均，
        // 表格每秒追加的也是这一组值，不再用累计平均。
        private double _secAvgT1, _secAvgT2, _secAvgT3, _secAvgT4, _secAvgT5, _secAvgT6, _secAvgT7;
        private bool _secAvgSet;

        public void SetSecondAverages(double t1, double t2, double t3, double t4, double t5, double t6, double t7)
        {
            _secAvgT1 = t1; _secAvgT2 = t2; _secAvgT3 = t3; _secAvgT4 = t4;
            _secAvgT5 = t5; _secAvgT6 = t6; _secAvgT7 = t7;
            _secAvgSet = true;
            OnPropertyChanged(nameof(SecAvgT1Display));
            OnPropertyChanged(nameof(SecAvgT2Display));
            OnPropertyChanged(nameof(SecAvgT3Display));
            OnPropertyChanged(nameof(SecAvgT4Display));
            OnPropertyChanged(nameof(SecAvgT5Display));
            OnPropertyChanged(nameof(SecAvgT6Display));
            OnPropertyChanged(nameof(SecAvgT7Display));
        }

        private bool _avgFrozen;

        /// <summary>
        /// 顶部「热电偶平均值」：数值由 CoreBridge 的段累加器（每收一帧就各自累加）结算后推过来，
        /// 本方法只负责显示，不再回扫表格。T1 只累加 T1、T2 只累加 T2……7 个通道各自成均值，
        /// AVG 取 T2~T6 五个的平均。n = 本段实际累到多少帧（300 ms 一帧）。
        /// freeze=true 表示段已结束（倒计时归零后再结算这一条），此后显示定版不再变。
        /// </summary>
        public void SetComputedAverages(double t1, double t2, double t3, double t4,
                                        double t5, double t6, double t7, int n, bool freeze)
        {
            if (n <= 0) return;
            // 一旦定版（本段 2 分钟结算过），两个页面都不再改，一直到流程结束 / 下一次「开始试验」。
            if (_avgFrozen) return;
            AvgT1 = t1; AvgT2 = t2; AvgT3 = t3; AvgT4 = t4;
            AvgT5 = t5; AvgT6 = t6; AvgT7 = t7;
            AvgFive = (AvgT2 + AvgT3 + AvgT4 + AvgT5 + AvgT6) / 5.0;
            SetAvgReady(true);
            if (freeze && !_avgFrozen)
            {
                _avgFrozen = true;   // 热电偶段 2 分钟平均值定版
                _log($"热电偶 2 分钟平均值已定版：累加 {n} 次。");
            }
        }

        /// <summary>倒计时是否已归零（由 CoreBridge 每帧按第 5 步 StepElapsedMs/StepWaitMs 写入）。</summary>
        public bool AvgCountDownDone { get; set; }

        /// <summary>重新开始一次试验时把平均值彻底清掉（连同冻结标志），回到 "--"。</summary>
        public void ResetAverages()
        {
            _avgFrozen = false;
            AvgCountDownDone = false;
            _resetAccumulators();      // 段累加器也归零，新一轮从 0 帧开始累
            AvgT1 = AvgT2 = AvgT3 = AvgT4 = AvgT5 = AvgT6 = AvgT7 = 0;
            AvgFive = 0;
            SetAvgReady(false);
        }

        private bool _avgReady;
        /// <summary>本段是否已经有可用的平均值（有数据才显示，段结束后保持显示）。</summary>
        public bool AvgReady => _avgReady;
        private void SetAvgReady(bool ready)
        {
            if (_avgReady == ready) return;
            _avgReady = ready;
            foreach (var n in new[]
                     {
                         nameof(AvgReady), nameof(AvgT1Display), nameof(AvgT2Display), nameof(AvgT3Display),
                         nameof(AvgT4Display), nameof(AvgT5Display), nameof(AvgT6Display), nameof(AvgT7Display),
                         nameof(AvgFiveDisplay)
                     })
            {
                OnPropertyChanged(n);
            }
        }

        public string AvgT1Display => AvgReady ? AvgT1.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string AvgT2Display => AvgReady ? AvgT2.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string AvgT3Display => AvgReady ? AvgT3.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string AvgT4Display => AvgReady ? AvgT4.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string AvgT5Display => AvgReady ? AvgT5.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string AvgT6Display => AvgReady ? AvgT6.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string AvgT7Display => AvgReady ? AvgT7.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string AvgFiveDisplay => AvgReady ? AvgFive.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string SecAvgT1Display => _live.CaptureActive && _secAvgSet ? _secAvgT1.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string SecAvgT2Display => _live.CaptureActive && _secAvgSet ? _secAvgT2.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string SecAvgT3Display => _live.CaptureActive && _secAvgSet ? _secAvgT3.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string SecAvgT4Display => _live.CaptureActive && _secAvgSet ? _secAvgT4.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string SecAvgT5Display => _live.CaptureActive && _secAvgSet ? _secAvgT5.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string SecAvgT6Display => _live.CaptureActive && _secAvgSet ? _secAvgT6.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string SecAvgT7Display => _live.CaptureActive && _secAvgSet ? _secAvgT7.ToString("F1", CultureInfo.InvariantCulture) : "--";
    }
}
