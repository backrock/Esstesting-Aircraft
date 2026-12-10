using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 曲线（缩放平移）页。绘图用 OxyPlot：三个 PlotView，X 轴（时间/秒）可滚轮缩放、
    /// 按住左键拖动平移，三条通道的时间范围互相同步；Y 轴按整段数据上下限固定并留 20% 余量。
    /// 数据源与 PageTrend 共用（实时快照 / 历史 CSV），业务逻辑与旧实现一致。
    /// </summary>
    public partial class PageTrendZoom : Page, Localization.ILangRefresh
    {
        private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly List<TrendPoint> _history = new();
        private readonly LinearAxis[] _xAxes = new LinearAxis[3];
        private readonly LinearAxis[] _yAxes = new LinearAxis[3];
        private readonly PlotModel[] _models = new PlotModel[3];
        private readonly LineSeries[] _series = new LineSeries[3];
        private bool _suppressSourceChange;
        private bool _loadingHistory;
        private bool _syncingAxes;
        private string _historyPath = "";
        private string _historySource = "";
        private string _historyError = "";
        private long? _liveOriginTimestamp;
        private long _lastLiveTimestamp = long.MinValue;
        private int _lastLiveCount = -1;
        private int _displayedPointCount;

        internal int DisplayedPointCount => _displayedPointCount;

        internal bool HasZoomableCharts => _models.All(model => model is not null) &&
            _xAxes.Length == 3 &&
            _xAxes.All(axis => axis is not null && axis.IsZoomEnabled && axis.IsPanEnabled);

        public PageTrendZoom()
        {
            InitializeComponent();
            ConfigureCharts();

            _refreshTimer.Tick += (_, _) => RefreshIfNeeded();
            Loaded += async (_, _) =>
            {
                _suppressSourceChange = true;
                RbLive.IsChecked = PageTrend.IsLiveSelected;
                RbHistory.IsChecked = !PageTrend.IsLiveSelected;
                _suppressSourceChange = false;
                _historyPath = PageTrend.SelectedHistoryPath;
                _refreshTimer.Start();
                if (RbHistory.IsChecked == true)
                    await LoadHistoryAsync(_historyPath);
                else
                    RefreshLiveIfNeeded(force: true);
            };
            Unloaded += (_, _) =>
            {
                _refreshTimer.Stop();
            };
        }

        private void ConfigureCharts()
        {
            var views = new[] { PressureChart, FlowChart, TemperatureChart };
            var colors = new[]
            {
                OxyColor.Parse("#4285F4"),
                OxyColor.Parse("#34C759"),
                OxyColor.Parse("#F25C5C")
            };
            var unitTitles = new[] { "bar", "L/min", "℃" };

            for (var i = 0; i < views.Length; i++)
            {
                var model = new PlotModel
                {
                    IsLegendVisible = false,
                    Background = OxyColors.White,
                    PlotAreaBorderColor = OxyColor.Parse("#E0E4EA"),
                    PlotAreaBorderThickness = new OxyThickness(1),
                    // 左边给 Y 轴标签、下边给时间轴留位置；NaN 表示按内容自动测宽。
                    PlotMargins = new OxyThickness(double.NaN, 10, 14, 40)
                };

                var xAxis = new LinearAxis
                {
                    Position = AxisPosition.Bottom,
                    Title = Localization.Lang.IsEnglish ? "Time (s)" : "时间 (秒)",
                    LabelFormatter = FormatElapsed,
                    FontSize = 11,
                    TitleFontSize = 12,
                    TitleColor = OxyColor.Parse("#5A6473"),
                    TextColor = OxyColor.Parse("#7A8494"),
                    AxislineColor = OxyColor.Parse("#D6DBE2"),
                    TicklineColor = OxyColor.Parse("#D6DBE2"),
                    AxislineStyle = LineStyle.Solid,
                    // 只给最小步长，实际间隔由 OxyPlot 按像素宽度自动放大，避免跨度大时标签叠成一团。
                    MinimumMajorStep = 20,
                    IntervalLength = 90,
                    MajorGridlineStyle = LineStyle.Solid,
                    MajorGridlineColor = OxyColor.Parse("#E8ECF1"),
                    MinorGridlineStyle = LineStyle.None,
                    IsZoomEnabled = true,
                    IsPanEnabled = true,
                    MinimumPadding = 0,
                    MaximumPadding = 0.02
                };
                // AxisChanged 在 OxyPlot 2.x 标记为「v4 可能移除」，2.2 仍是轴缩放/平移的唯一通知。
#pragma warning disable CS0618
                xAxis.AxisChanged += (_, _) => SyncTimeRange(xAxis);
#pragma warning restore CS0618

                var yAxis = new LinearAxis
                {
                    Position = AxisPosition.Left,
                    Title = unitTitles[i],
                    FontSize = 11,
                    TitleFontSize = 12,
                    TitleColor = OxyColor.Parse("#5A6473"),
                    TextColor = OxyColor.Parse("#7A8494"),
                    AxislineColor = OxyColor.Parse("#D6DBE2"),
                    TicklineColor = OxyColor.Parse("#D6DBE2"),
                    AxislineStyle = LineStyle.Solid,
                    MinimumMajorStep = 0,
                    IntervalLength = 60,
                    MajorGridlineStyle = LineStyle.Solid,
                    MajorGridlineColor = OxyColor.Parse("#E8ECF1"),
                    MinorGridlineStyle = LineStyle.None,
                    // 只允许沿时间轴缩放/平移，Y 轴锁死。
                    IsZoomEnabled = false,
                    IsPanEnabled = false
                };

                var series = new LineSeries
                {
                    Color = colors[i],
                    StrokeThickness = 2,
                    MarkerType = MarkerType.None,
                    // 鼠标悬停时的数值格式：{4} 是这一点的 Y 值（压力/流量/温度），
                    // 之前写的 {2} 是 X 值（时间），所以只看得到 208 这种秒数。
                    TrackerFormatString = "{4:0.###} " + unitTitles[i]
                };

                model.Axes.Add(xAxis);
                model.Axes.Add(yAxis);
                model.Series.Add(series);

                _xAxes[i] = xAxis;
                _yAxes[i] = yAxis;
                _models[i] = model;
                _series[i] = series;
                views[i].Model = model;
            }
        }

        private static string FormatElapsed(double seconds) =>
            double.IsFinite(seconds)
                ? seconds.ToString(seconds >= 10 ? "0" : "0.0", CultureInfo.InvariantCulture) + "s"
                : "";

        /// <summary>一条通道被缩放/平移后，把 X 轴范围抄给另外两条。</summary>
        private void SyncTimeRange(LinearAxis source)
        {
            if (_syncingAxes) return;
            _syncingAxes = true;
            try
            {
                var min = source.ActualMinimum;
                var max = source.ActualMaximum;
                if (!double.IsFinite(min) || !double.IsFinite(max) || max <= min) return;
                foreach (var axis in _xAxes)
                {
                    if (axis is null || ReferenceEquals(axis, source)) continue;
                    // 只改「视图范围」，不要写 Minimum/Maximum —— 硬边界会把后续拖拽平移夹死。
                    axis.Zoom(min, max);
                }
            }
            finally
            {
                _syncingAxes = false;
            }
            foreach (var model in _models)
                model?.InvalidatePlot(false);
        }

        private void BtnResetZoom_Click(object sender, RoutedEventArgs e)
            => ResetZoom();

        private async void SourceChanged(object sender, RoutedEventArgs e)
        {
            if (_suppressSourceChange || !IsLoaded) return;
            var live = RbLive.IsChecked == true;
            PageTrend.RememberSourceSelection(live);
            if (live)
            {
                _historyError = "";
                ResetZoom();
                RefreshLiveIfNeeded(force: true);
            }
            else
            {
                await LoadHistoryAsync(_historyPath.Length > 0
                    ? _historyPath
                    : PageTrend.SelectedHistoryPath);
            }
        }

        private async void BtnChooseHistory_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择历史曲线 CSV 文件",
                Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

            _suppressSourceChange = true;
            RbHistory.IsChecked = true;
            _suppressSourceChange = false;
            PageTrend.RememberSourceSelection(live: false);
            await SelectHistoryFileAsync(dialog.FileName);
        }

        internal async Task SelectHistoryFileAsync(string filePath)
        {
            _suppressSourceChange = true;
            RbHistory.IsChecked = true;
            _suppressSourceChange = false;
            PageTrend.RememberSourceSelection(live: false);
            await LoadHistoryAsync(filePath);
        }

        private async Task LoadHistoryAsync(string? filePath)
        {
            if (_loadingHistory) return;
            _loadingHistory = true;
            BtnChooseHistory.IsEnabled = false;
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    _history.Clear();
                    _historyPath = "";
                    _historySource = "";
                    _historyError = "";
                    UpdateSeries(_history);
                    TbSourceInfo.Text = Localization.Lang.IsEnglish ? "Choose a history CSV file" : "请选择历史 CSV 文件";
                    UpdateEmptyHint();
                    return;
                }

                // 历史 CSV 全由 WPF 自己解析（C++ 不再参与曲线文件）。
                var loaded = new List<TrendPoint>();
                var loadError = "";
                var source = "";
                await Task.Run(() =>
                {
                    if (Services.TrendCsvStore.TryLoadAny(filePath, out var pts, out var src, out var err))
                    {
                        loaded = pts;
                        source = src;
                    }
                    else
                    {
                        loadError = err;
                    }
                });
                if (!IsLoaded) return;
                if (loaded.Count < 2)
                {
                    _historyError = Localization.Lang.IsEnglish ? (string.IsNullOrWhiteSpace(loadError) ? "unsupported format or not enough valid data" : loadError) : (string.IsNullOrWhiteSpace(loadError) ? "文件格式不支持或有效数据不足" : loadError);
                    TbSourceInfo.Text = (Localization.Lang.IsEnglish ? _historyError + ": " : _historyError + "：") + System.IO.Path.GetFileName(filePath);
                    UpdateEmptyHint();
                    return;
                }

                _history.Clear();
                _history.AddRange(loaded);
                _historyPath = filePath;
                _historySource = source;
                _historyError = "";
                PageTrend.RememberSourceSelection(live: false, filePath);
                ResetZoom();
                UpdateSeries(_history);
                TbSourceInfo.Text = $"{_historySource} · {_history.Count} {(Localization.Lang.IsEnglish ? "pts" : "点")} · {System.IO.Path.GetFileName(filePath)}";
                UpdateEmptyHint();
            }
            catch (Exception ex)
            {
                _historyError = (Localization.Lang.IsEnglish ? "Failed to read the history file: " : "读取历史文件失败：") + ex.Message;
                TbSourceInfo.Text = _historyError;
                UpdateEmptyHint();
            }
            finally
            {
                _loadingHistory = false;
                BtnChooseHistory.IsEnabled = true;
            }
        }

        private void RefreshLiveIfNeeded(bool force = false)
        {
            if (!IsLoaded || RbLive.IsChecked != true) return;
            var vm = DataContext as MainViewModel;
            var points = vm?.GetTrendSnapshot() ?? Array.Empty<TrendPoint>();
            var lastTimestamp = points.Length > 0 ? points[^1].Ts : long.MinValue;
            if (!force && lastTimestamp == _lastLiveTimestamp && points.Length == _lastLiveCount)
                return;

            _lastLiveTimestamp = lastTimestamp;
            _lastLiveCount = points.Length;
            var windowMs = Math.Max(10, vm?.TimeWindowSec ?? 120) * 1000L;
            var start = points.Length == 0 ? long.MinValue : points[^1].Ts - windowMs;
            var visible = points.Where(point => point.Ts >= start).ToList();
            if (visible.Count > 0 &&
                (!_liveOriginTimestamp.HasValue || visible[0].Ts < _liveOriginTimestamp.Value))
                _liveOriginTimestamp = visible[0].Ts;
            UpdateSeries(visible, _liveOriginTimestamp);
            var status = vm?.TrendSource ?? "等待实时数据";
            TbSourceInfo.Text = $"{status} · {visible.Count} 点";
            UpdateEmptyHint();
        }

        private void RefreshIfNeeded()
        {
            if (!IsLoaded) return;
            if (RbLive.IsChecked != true && PageTrend.ShouldAutoSelectLive(DataContext as MainViewModel))
            {
                _suppressSourceChange = true;
                RbLive.IsChecked = true;
                _suppressSourceChange = false;
                PageTrend.RememberAutomaticLiveSelection();
            }
            if (RbLive.IsChecked == true)
                RefreshLiveIfNeeded();
        }

        private void UpdateSeries(IReadOnlyList<TrendPoint> points, long? originOverride = null)
        {
            _displayedPointCount = points.Count;
            if (points.Count < 2)
            {
                FillSeries(_series[0], points, 0, point => point.Pressure);
                FillSeries(_series[1], points, 0, point => point.Flow);
                FillSeries(_series[2], points, 0, point => point.Temperature);
                ClearYRange();
                InvalidateAll(true);
                return;
            }

            var origin = originOverride ?? points[0].Ts;
            FillSeries(_series[0], points, origin, point => point.Pressure);
            FillSeries(_series[1], points, origin, point => point.Flow);
            FillSeries(_series[2], points, origin, point => point.Temperature);
            ApplyYRange(0, points, point => point.Pressure);
            ApplyYRange(1, points, point => point.Flow);
            ApplyYRange(2, points, point => point.Temperature);
            InvalidateAll(true);
        }

        /// <summary>按整段数据（不是当前可见窗口）的全局 min/max 固定 Y 轴，上下各留 20% 余量。</summary>
        private void ApplyYRange(int index, IReadOnlyList<TrendPoint> points, Func<TrendPoint, double> selector)
        {
            var axis = _yAxes[index];
            if (axis is null) return;
            double min = double.MaxValue, max = double.MinValue;
            foreach (var point in points)
            {
                var value = selector(point);
                if (!double.IsFinite(value)) continue;
                if (value < min) min = value;
                if (value > max) max = value;
            }
            if (min > max)
            {
                axis.Minimum = double.NaN;
                axis.Maximum = double.NaN;
                return;
            }
            var pad = (max - min) * 0.2;
            if (pad <= 0) pad = Math.Max(Math.Abs(max) * 0.2, 1.0);
            axis.Minimum = min - pad;
            axis.Maximum = max + pad;
        }

        private void ClearYRange()
        {
            foreach (var axis in _yAxes)
            {
                if (axis is null) continue;
                axis.Minimum = double.NaN;
                axis.Maximum = double.NaN;
            }
        }

        private void ResetZoom()
        {
            _syncingAxes = true;
            try
            {
                foreach (var axis in _xAxes)
                {
                    if (axis is null) continue;
                    // 回到「自动」：清掉视图范围，由数据范围重新决定。
                    axis.Reset();
                }
            }
            finally
            {
                _syncingAxes = false;
            }
            InvalidateAll(true);
        }

        /// <summary>切换语言后重刷轴标题、来源说明与空态提示（这些都是代码拼出来的）。</summary>
        public void RefreshLang()
        {
            var timeTitle = Localization.Lang.IsEnglish ? "Time (s)" : "时间 (秒)";
            foreach (var ax in _xAxes)
                if (ax is not null) ax.Title = timeTitle;

            if (RbHistory.IsChecked == true && !string.IsNullOrWhiteSpace(_historyPath) && _history.Count > 0
                && string.IsNullOrWhiteSpace(_historyError))
            {
                TbSourceInfo.Text = $"{_historySource} · {_history.Count} {(Localization.Lang.IsEnglish ? "pts" : "点")} · {System.IO.Path.GetFileName(_historyPath)}";
            }
            else if (RbLive.IsChecked == true)
            {
                TbSourceInfo.Text = Localization.Lang.IsEnglish ? "Live sampling" : "实时采集";
            }

            UpdateEmptyHint();
            InvalidateAll(true);
        }

        private void InvalidateAll(bool updateData)
        {
            foreach (var model in _models)
                model?.InvalidatePlot(updateData);
        }

        /// <summary>把一条通道的数据点灌进 OxyPlot；无效值用 DataPoint.Undefined 断开，和旧的 null 点语义一致。</summary>
        private static void FillSeries(
            LineSeries series, IReadOnlyList<TrendPoint> points, long origin, Func<TrendPoint, double> selector)
        {
            if (series is null) return;
            series.Points.Clear();
            foreach (var point in points)
            {
                var value = selector(point);
                series.Points.Add(double.IsFinite(value)
                    ? new DataPoint((point.Ts - origin) / 1000.0, value)
                    : DataPoint.Undefined);
            }
        }

        private void UpdateEmptyHint()
        {
            EmptyHint.Visibility = _displayedPointCount >= 2 ? Visibility.Collapsed : Visibility.Visible;
            EmptyHint.Text = RbLive.IsChecked == true
                ? (Localization.Lang.IsEnglish
                    ? "No live data yet - check that the acquisition service is running and samples are arriving."
                    : "实时采集暂无数据；请确认采集服务正在运行且已收到采样。")
                : string.IsNullOrWhiteSpace(_historyError)
                    ? (Localization.Lang.IsEnglish
                        ? "Choose a history CSV file to display the curve."
                        : "请选择历史 CSV 文件以显示曲线。")
                    : _historyError;
        }
    }
}

