// =============================================================================
// TrendFeedViewModel：曲线页的数据源与内存缓冲
//   TrendSource / TrendSourceBrief —— 数据到底来自哪一路（从站 APP 汇总口 127.0.0.1:502 / 直连模块），
//                                    由 CoreBridge 从快照 modbus.devices 算出来，界面只显示不猜。
//   ShowPressure / ShowTemperature / ShowFlow —— 三条曲线是否画（曲线页勾选）。
//   AddTrendPoint / GetTrendSnapshot —— 内存缓冲，最多 TrendCapacity 个点
//                                     （300 ms 一帧约 3.3 点/秒、约 60 分钟），
//                                     更长的时间跨度靠 Ui\data\RYCURVE 的 CSV + “选择历史文件”。
// 缓冲跨页存活：页面切走再回来，曲线还在；整个窗口关掉才随 VM 一起释放。
// =============================================================================
using System.Collections.Generic;

namespace WpfAppUI.ViewModels
{
    public sealed class TrendFeedViewModel : NotifyVm
    {
        public const int TrendCapacity = 12000;

        private readonly List<TrendPoint> _trend = new();
        private readonly object _trendLock = new();

        // 数据到底来自哪一路：从站 APP 汇总口（127.0.0.1:502 / 24 字）还是备用直连模块。
        // 由 CoreBridge 从快照 modbus.devices 里算出来，曲线页直接显示，不再靠猜。
        private string _trendSource = "";
        public string TrendSource { get => _trendSource; set => Set(ref _trendSource, value); }

        // 精简版（一行）：角色 + ip:port + 状态，不含 raw 与逐通道工程量，给小看板和底部状态行用。
        private string _trendSourceBrief = "";
        public string TrendSourceBrief { get => _trendSourceBrief; set => Set(ref _trendSourceBrief, value); }

        public bool ShowPressure { get; set; } = true;
        public bool ShowTemperature { get; set; } = true;
        public bool ShowFlow { get; set; } = true;

        public void AddTrendPoint(long ts, double pressure, double temperature, double flow,
                                  IReadOnlyDictionary<string, double>? modules = null)
        {
            lock (_trendLock)
            {
                _trend.Add(new TrendPoint
                {
                    Ts = ts,
                    Pressure = pressure,
                    Temperature = temperature,
                    Flow = flow,
                    Modules = modules ?? new Dictionary<string, double>()
                });
                if (_trend.Count > TrendCapacity)
                {
                    _trend.RemoveRange(0, _trend.Count - TrendCapacity);
                }
            }
        }

        public TrendPoint[] GetTrendSnapshot()
        {
            lock (_trendLock)
            {
                return _trend.ToArray();
            }
        }
    }
}
