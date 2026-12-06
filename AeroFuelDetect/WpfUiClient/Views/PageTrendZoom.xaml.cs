using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Measure;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.Win32;
using SkiaSharp;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    public partial class PageTrendZoom : Page
    {
        private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly List<TrendPoint> _history = new();
        private readonly Axis[] _xAxes = new Axis[3];
        // Y 轴只按"整段数据"的全局上下限定一次，留 20% 余量；X 缩放/平移不再动 Y。
        private readonly Axis[] _yAxes = new Axis[3];
        private readonly LineSeries<ObservablePoint> _pressure = CreateSeries(SKColors.DodgerBlue);
        private readonly LineSeries<ObservablePoint> _flow = CreateSeries(SKColors.MediumSeaGreen);
        private readonly LineSeries<ObservablePoint> _temperature = CreateSeries(SKColors.IndianRed);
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
        internal bool HasZoomableCharts => _xAxes.Length == 3 &&
            _xAxes.All(axis => axis is not null) &&
            new[] { PressureChart, FlowChart, TemperatureChart }
                .All(chart => chart.ZoomMode == ZoomAndPanMode.X);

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

        private static LineSeries<ObservablePoint> CreateSeries(SKColor color) => new()
        {
            GeometrySize = 0,
            LineSmoothness = 0,
            Stroke = new SolidColorPaint(color) { StrokeThickness = 2 },
            Fill = null
        };

        private void ConfigureCharts()
        {
            var charts = new[] { PressureChart, FlowChart, TemperatureChart };
            for (int i = 0; i < charts.Length; i++)
            {
                var axis = new Axis
                {
                    Name = "时间 (秒)",
                    Labeler = FormatElapsed,
                    TextSize = 11
                };
                _xAxes[i] = axis;
                axis.PropertyChanged += OnXAxisChanged;
                charts[i].XAxes = new[] { axis };
                charts[i].ZoomMode = ZoomAndPanMode.X;
            }

            PressureChart.Series = new ISeries[] { _pressure };
            FlowChart.Series = new ISeries[] { _flow };
            TemperatureChart.Series = new ISeries[] { _temperature };
            _yAxes[0] = new Axis { Name = "bar" };
            _yAxes[1] = new Axis { Name = "L/min" };
            _yAxes[2] = new Axis { Name = "℃" };
            PressureChart.YAxes = new[] { _yAxes[0] };
            FlowChart.YAxes = new[] { _yAxes[1] };
            TemperatureChart.YAxes = new[] { _yAxes[2] };
        }

        private static string FormatElapsed(double seconds) =>
            double.IsFinite(seconds)
                ? seconds.ToString(seconds >= 10 ? "0" : "0.0", CultureInfo.InvariantCulture) + "s"
                : "";

        private void OnXAxisChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_syncingAxes || (e.PropertyName != nameof(Axis.MinLimit) &&
                                 e.PropertyName != nameof(Axis.MaxLimit)) ||
                sender is not Axis source)
                return;

            _syncingAxes = true;
            try
            {
                foreach (var axis in _xAxes)
                {
                    if (ReferenceEquals(axis, source)) continue;
                    axis.MinLimit = source.MinLimit;
                    axis.MaxLimit = source.MaxLimit;
                }
            }
            finally
            {
                _syncingAxes = false;
            }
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
                    TbSourceInfo.Text = "请选择历史 CSV 文件";
                    UpdateEmptyHint();
                    return;
                }

                var data = await CoreApi.RunAsync(() => CoreApi.TrendFile(filePath));
                if (!IsLoaded) return;
                if (data is null ||
                    !data.Value.TryGetProperty("points", out var points) ||
                    points.ValueKind != JsonValueKind.Array ||
                    points.GetArrayLength() < 2)
                {
                    _historyError = "文件格式不支持或有效数据不足";
                    TbSourceInfo.Text = $"{_historyError}：{System.IO.Path.GetFileName(filePath)}";
                    UpdateEmptyHint();
                    return;
                }

                var loaded = new List<TrendPoint>(points.GetArrayLength());
                foreach (var point in points.EnumerateArray())
                {
                    loaded.Add(new TrendPoint
                    {
                        Ts = (long)(point.GetProperty("t").GetDouble() * 1000.0),
                        Pressure = point.GetProperty("p").GetDouble(),
                        Temperature = point.GetProperty("ti").GetDouble(),
                        Flow = point.GetProperty("f").GetDouble()
                    });
                }

                _history.Clear();
                _history.AddRange(loaded);
                _historyPath = filePath;
                _historySource = data.Value.TryGetProperty("source", out var source)
                    ? source.GetString() ?? "" : "";
                _historyError = "";
                PageTrend.RememberSourceSelection(live: false, filePath);
                ResetZoom();
                UpdateSeries(_history);
                TbSourceInfo.Text = $"{_historySource} · {_history.Count} 点 · {System.IO.Path.GetFileName(filePath)}";
                UpdateEmptyHint();
            }
            catch (Exception ex)
            {
                _historyError = "读取历史文件失败：" + ex.Message;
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
                _pressure.Values = Array.Empty<ObservablePoint>();
                _flow.Values = Array.Empty<ObservablePoint>();
                _temperature.Values = Array.Empty<ObservablePoint>();
                ClearYRange();
                return;
            }

            var origin = originOverride ?? points[0].Ts;
            _pressure.Values = CreateValues(points, origin, point => point.Pressure);
            _flow.Values = CreateValues(points, origin, point => point.Flow);
            _temperature.Values = CreateValues(points, origin, point => point.Temperature);
            ApplyYRange(0, points, point => point.Pressure);
            ApplyYRange(1, points, point => point.Flow);
            ApplyYRange(2, points, point => point.Temperature);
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
            if (min > max) { axis.MinLimit = null; axis.MaxLimit = null; return; }
            var pad = (max - min) * 0.2;
            if (pad <= 0) pad = Math.Max(Math.Abs(max) * 0.2, 1.0);
            axis.MinLimit = min - pad;
            axis.MaxLimit = max + pad;
        }

        private void ClearYRange()
        {
            foreach (var axis in _yAxes)
            {
                if (axis is null) continue;
                axis.MinLimit = null;
                axis.MaxLimit = null;
            }
        }

        private void ResetZoom()
        {
            _syncingAxes = true;
            try
            {
                foreach (var axis in _xAxes)
                {
                    axis.MinLimit = null;
                    axis.MaxLimit = null;
                }
            }
            finally
            {
                _syncingAxes = false;
            }
        }

        private static List<ObservablePoint> CreateValues(
            IReadOnlyList<TrendPoint> points, long origin, Func<TrendPoint, double> selector)
        {
            var values = new List<ObservablePoint>(points.Count);
            foreach (var point in points)
            {
                var value = selector(point);
                values.Add(double.IsFinite(value)
                    ? new ObservablePoint((point.Ts - origin) / 1000.0, value)
                    : null!);
            }
            return values;
        }

        private void UpdateEmptyHint()
        {
            EmptyHint.Visibility = _displayedPointCount >= 2 ? Visibility.Collapsed : Visibility.Visible;
            EmptyHint.Text = RbLive.IsChecked == true
                ? "实时采集暂无数据；请确认采集服务正在运行且已收到采样。"
                : string.IsNullOrWhiteSpace(_historyError)
                    ? "请选择历史 CSV 文件以显示曲线。"
                    : _historyError;
        }
    }
}
