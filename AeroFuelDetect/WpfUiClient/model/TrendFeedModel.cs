// =============================================================================
// TrendFeedModel：曲线页的数据源与内存缓冲
//   TrendSource / TrendSourceBrief —— 数据到底来自哪一路（从站 APP 汇总口 127.0.0.1:502 / 直连模块），
//                                    由 BridgeService 从快照 modbus.devices 算出来，界面只显示不猜。
//   ShowPressure / ShowTemperature / ShowFlow —— 三条曲线是否画（曲线页勾选）。
//   AddTrendPoint / GetTrendSnapshot —— 内存缓冲，最多 TrendCapacity 个点
//                                     （300 ms 一帧约 3.3 点/秒、约 60 分钟），
//                                     更长的时间跨度靠 Ui\data\RYCURVE 的 CSV + “选择历史文件”。
// 缓冲跨页存活：页面切走再回来，曲线还在；整个窗口关掉才随 VM 一起释放。
//
// 2026-12-25（性能）：
//   1) 内部改定长数组的环形缓冲：原来满了以后 RemoveRange(0,n)，每加一个点整段搬移；现在零搬移。
//   2) GetTrendSnapshot 返回一个**复用的视图对象**，按下标直接读环形缓冲：
//      原来每拍 ToArray()（12000 点 ≈ 94 KB 垃圾），曲线页每 500 ms 调两次 → 每秒 ≈ 376 KB 垃圾。
//      现在取快照不分配、不拷贝，代价只是一次下标取模。
//   3) 没有多通道数据时复用同一个空字典，不再每点 new 一个。
//   契约：视图对象每拍被重新绑定，**只在本次重绘内有效**，调用方不要跨帧保存（曲线页只在本帧用）。
// =============================================================================
using System;
using System.Collections;
using System.Collections.Generic;

namespace WpfAppUI.Model
{
    /// <summary>
    /// 环形缓冲上的只读窗口。同一个实例被反复重新绑定，取快照零分配。
    /// 按下标从 ring 读，跨界处自动回绕，所以外部看到的就是一段连续的时间序列。
    /// </summary>
    public sealed class TrendSnapshot : IReadOnlyList<TrendPointModel>
    {
        private TrendPointModel[] _ring = Array.Empty<TrendPointModel>();
        private int _start, _count, _cap;

        internal void Bind(TrendPointModel[] ring, int start, int count, int cap)
        {
            _ring = ring; _start = start; _count = count; _cap = cap;
        }

        public int Count => _count;

        public TrendPointModel this[int i]
        {
            get
            {
                if ((uint)i >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(i));
                var at = _start + i;
                if (at >= _cap) at -= _cap;
                return _ring[at];
            }
        }

        public IEnumerator<TrendPointModel> GetEnumerator()
        {
            for (var i = 0; i < _count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class TrendFeedModel : NotifyModel
    {
        public const int TrendCapacity = 12000;

        private readonly TrendPointModel[] _ring = new TrendPointModel[TrendCapacity];
        private readonly TrendSnapshot _snapshot = new();
        private readonly object _trendLock = new();
        private int _head;       // 环形写指针
        private int _start;      // 最老的元素位置（满了以后前移）
        private int _count;      // 当前有效点数

        // 数据到底来自哪一路：从站 APP 汇总口（127.0.0.1:502 / 24 字）还是备用直连模块。
        // 由 BridgeService 从快照 modbus.devices 里算出来，曲线页直接显示，不再靠猜。
        private string _trendSource = "";
        public string TrendSource { get => _trendSource; set => Set(ref _trendSource, value); }

        // 精简版（一行）：角色 + ip:port + 状态，不含 raw 与逐通道工程量，给小看板和底部状态行用。
        private string _trendSourceBrief = "";
        public string TrendSourceBrief { get => _trendSourceBrief; set => Set(ref _trendSourceBrief, value); }

        public bool ShowPressure { get; set; } = true;
        public bool ShowTemperature { get; set; } = true;
        public bool ShowFlow { get; set; } = true;

        /// <summary>当前缓冲里的点数（不需要取快照的场合用它）。</summary>
        public int Count
        {
            get { lock (_trendLock) return _count; }
        }

        public void AddTrendPoint(long ts, double pressure, double temperature, double flow,
                                  IReadOnlyDictionary<string, double>? modules = null)
        {
            lock (_trendLock)
            {
                _ring[_head] = new TrendPointModel
                {
                    Ts = ts,
                    Pressure = pressure,
                    Temperature = temperature,
                    Flow = flow,
                    // 没有多通道数据时复用同一个空字典，不再每点 new 一个
                    Modules = modules ?? TrendPointModel.EmptyModules
                };
                _head++;
                if (_head == TrendCapacity) _head = 0;
                if (_count < TrendCapacity) _count++;
                else { _start++; if (_start == TrendCapacity) _start = 0; }
            }
        }

        /// <summary>取当前缓冲的只读视图（复用实例，零分配；下一拍会被重新绑定）。</summary>
        public TrendSnapshot GetTrendSnapshot()
        {
            lock (_trendLock)
            {
                _snapshot.Bind(_ring, _start, _count, TrendCapacity);
                return _snapshot;
            }
        }
    }
}
