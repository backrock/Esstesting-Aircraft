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
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Series;
using OxyPlot.Wpf;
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
        // 提示框只在点击后闪一下，0.5 秒就收起；鼠标移出图表也立刻收起
        private readonly DispatcherTimer _trackerHideTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
        private readonly List<TrendPoint> _history = new();
        private readonly LinearAxis[] _xAxes = new LinearAxis[3];
        private readonly LinearAxis[] _yAxes = new LinearAxis[3];
        private readonly PlotModel[] _models = new PlotModel[3];
        private readonly LineSeries[] _series = new LineSeries[3];
        private readonly TextAnnotation?[] _endStart = new TextAnnotation?[3];   // 视图左端的起点时刻
        private readonly TextAnnotation?[] _endStop = new TextAnnotation?[3];    // 视图右端的止点时刻
        private bool _suppressSourceChange;
        private bool _loadingHistory;
        private bool _syncingAxes;
        private bool _userPanning;            // 正在按住鼠标拖动：这一刻暂停跟随，松手后停在“落后的秒数”上继续走
        private double _winSpanSec;           // 窗口宽度（秒）；0 = 用 TimeWindowSec 默认宽度
        private double _winLagSec;            // 窗口右端落后最新数据多少秒；0 = 完全贴着最新
        private double _dragX0, _dragLag0, _dragSpan0;

        private long? _liveOriginTimestamp;   // 实时曲线的时间原点（这段实时数据的第一个点），固定不动
        private double _xSpanSec = 120;       // 当前 X 轴窗口跨度（秒），只用来决定刻度单位（秒 / 分:秒 / 时:分）
        private long _trackerOrigin;          // 当前这组数据的起点时间戳，用于把光标点的相对秒换算成钟点
        private string _historyPath = "";
        private string _historySource = "";
        private string _historyError = "";
        private long _lastLiveTimestamp = long.MinValue;
        private int _lastLiveCount = -1;
        private int _displayedPointCount;
        private bool _zoomWired;          // 三个图的滚轮/拖动事件是否已接上

        internal int DisplayedPointCount => _displayedPointCount;

        internal bool HasZoomableCharts => _zoomWired &&
            _models.All(model => model is not null) &&
            _xAxes.Length == 3 &&
            _xAxes.All(axis => axis is not null);

        public PageTrendZoom()
        {
            InitializeComponent();
            ConfigureCharts();

            _refreshTimer.Tick += (_, _) => RefreshIfNeeded();
            _trackerHideTimer.Tick += (_, _) => HideTrackers();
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

        /// <summary>
        /// 主题令牌 → OxyColor。OxyPlot 只接受颜色值，这里从主题 Brush 的颜色转一次；
        /// 取不到时返回 Undefined，OxyPlot 会按“不描画”处理，不会退回到某个写死的颜色。
        /// </summary>
        private static OxyColor ThemeOxy(string brushKey)
        {
            var c = AeroFuelDetect.Themes.ThemeBrushes.GetColor(brushKey);
            return c is { } v ? OxyColor.FromArgb(v.A, v.R, v.G, v.B) : OxyColors.Undefined;
        }

        private void ConfigureCharts()
        {
            var views = new[] { PressureChart, FlowChart, TemperatureChart };
            var colors = new[]
            {
                ThemeOxy("Blue.Series.Brush"),
                ThemeOxy("Green.Series.Brush"),
                ThemeOxy("Red.Series.Brush")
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
                    // 横轴不再放“时间”字样：刻度本身已经是 0s/1:20 这种时长，轴标题多余。
                    Title = string.Empty,
                    LabelFormatter = FormatElapsed,
                    FontSize = 11,
                    TitleFontSize = 12,
                    TitleColor = OxyColor.Parse("#5A6473"),
                    TextColor = OxyColor.Parse("#7A8494"),
                    AxislineColor = OxyColor.Parse("#D6DBE2"),
                    TicklineColor = OxyColor.Parse("#D6DBE2"),
                    AxislineStyle = LineStyle.Solid,
                    // 步长交给 OxyPlot 按像素宽度自动挑（IntervalLength 控疏密）。
                    // 之前写死 20 秒，刚开始几秒数据的轴上一个刻度都没有，只剩 0.0s。
                    MinimumMajorStep = 0,
                    IntervalLength = 90,
                    MajorGridlineStyle = LineStyle.Solid,
                    MajorGridlineColor = OxyColor.Parse("#E8ECF1"),
                    MinorGridlineStyle = LineStyle.None,
                    // 时间轴的缩放/平移由本页自己算（见 ChartCanvas_* 里的事件），
                    // 关掉 OxyPlot 自带的滚轮/拖动，避免两套逻辑打架、轴跑到奇怪的时间上。
                    IsZoomEnabled = false,
                    IsPanEnabled = false,
                    MinimumPadding = 0,
                    MaximumPadding = 0.02,
                    // 时间从 0 秒起算，左边界钉死在 0：缩放到最早也只到 0，不会再出现 -3s / -8s。
                    Minimum = 0
                };
                // 三通道的 X 范围由 ApplyFollowWindow 统一设置，不再靠 AxisChanged 互相抄。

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
                // 两端时刻：轴的刻度只放「相对多久」，绝对起止时间贴在图的左上 / 右上，短且不会糊。
                _endStart[i] = MakeEndLabel(OxyPlot.HorizontalAlignment.Left);
                _endStop[i] = MakeEndLabel(OxyPlot.HorizontalAlignment.Right);
                if (_endStart[i] is not null) model.Annotations.Add(_endStart[i]!);
                if (_endStop[i] is not null) model.Annotations.Add(_endStop[i]!);
                views[i].Model = model;
                // 缩放 / 平移都自己算：缩放只改窗口宽度，平移只改「落后最新多少秒」，
                // 窗口本身一直跟着最新数据往前走，拖完不会白拖。
                int ch = i;
                views[i].PreviewMouseWheel += (_, e) => ZoomAt(views[ch], e);
                views[i].PreviewMouseDown += (_, e) => BeginPan(views[ch], e);
                views[i].PreviewMouseMove += (_, e) => MovePan(views[ch], e);
                views[i].PreviewMouseUp += (_, e) => EndPan(views[ch], e);
                // 点击图表时自己算好提示文字（含换算后的真实时刻），再交给 PlotView 显示，
                // 不再依赖 OxyPlot 只能格式化数字的 TrackerFormatString。
                views[i].PreviewMouseLeftButtonDown += (_, e) =>
                {
                    if (ShowCustomTracker(views[ch], ch)) e.Handled = true;
                };
                views[i].MouseLeave += (_, _) => HideTrackers();   // 鼠标离开图表，提示框立刻收起
            }
            _zoomWired = true;   // 缩放/平移走自家 ZoomAt/BeginPan/MovePan/EndPan，OxyPlot 内置缩放是关掉的
        }

        /// <summary>
        /// 时间轴刻度：按当前窗口跨度自适应单位。
        /// 跨度 ≤150 秒用秒（0s / 7.5s），≤2 小时用 分:秒（2:30），再长用 时:分（1:20）。
        /// 轴上只放「从开始到现在多久」，绝对时间在图外的「开始 HH:mm:ss」。
        /// </summary>
        private string FormatElapsed(double seconds)
        {
            if (!double.IsFinite(seconds)) return "";
            if (seconds < 0) seconds = 0;
            if (_xSpanSec <= 150)
                return seconds.ToString(seconds >= 10 ? "0" : "0.0", CultureInfo.InvariantCulture) + "s";
            long s = (long)Math.Round(seconds);
            if (_xSpanSec <= 2 * 3600)
                return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", s / 60, s % 60);
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", s / 3600, (s % 3600) / 60);
        }

        /// <summary>一条通道被缩放/平移后，把 X 轴范围抄给另外两条。</summary>
        private void SyncTimeRange(LinearAxis source) { /* 已由 ApplyFollowWindow 统一设置三轴 */ }

        // ============ 自己算的缩放 / 平移（不依赖 OxyPlot 内部轴状态） ============
        private double LiveLastSec()
        {
            var points = (DataContext as MainViewModel)?.GetTrendSnapshot() ?? Array.Empty<TrendPoint>();
            return points.Length == 0 ? 0
                : (points[^1].Ts - (_liveOriginTimestamp ?? points[0].Ts)) / 1000.0;
        }

        private static double PlotFrac(PlotView view, System.Windows.Point p)
        {
            var area = view.ActualModel?.PlotArea;
            if (area is not { } rect || rect.Width <= 1) return 0.5;
            var f = (p.X - rect.Left) / rect.Width;
            return f < 0 ? 0 : f > 1 ? 1 : f;
        }

        private void ZoomAt(PlotView view, System.Windows.Input.MouseWheelEventArgs e)
        {
            var last = LiveLastSec();
            if (last <= 0) return;
            double cap = Math.Max(5, (DataContext as MainViewModel)?.TimeWindowSec ?? 120);
            // 基准：已经缩放过就用选好的宽度；没缩放过就用「当前轴实际跨度」（不是 120 秒），
            // 否则数据不满 120 秒时第一次滚轮会以整段为基准、放大等于没放大。
            double span = _winSpanSec > 1 ? _winSpanSec
                         : (_xSpanSec > 1 ? _xSpanSec : cap);
            double lag = _winLagSec > 0 ? _winLagSec : 0;
            double right = last - lag;
            double frac = PlotFrac(view, e.GetPosition(view));
            double anchor = right - span * (1 - frac);

            double factor = e.Delta > 0 ? 0.8 : 1.25;
            double newSpan = span * factor;
            newSpan = Math.Clamp(newSpan, 5.0, Math.Max(5.0, last));
            double newRight = anchor + newSpan * (1 - frac);
            if (newRight > last) newRight = last;
            double newLag = Math.Clamp(last - newRight, 0, Math.Max(0, last - 5));

            _winSpanSec = newSpan;
            _winLagSec = newLag;
            ApplyFollowWindow((DataContext as MainViewModel)?.GetTrendSnapshot() ?? Array.Empty<TrendPoint>(), DataContext as MainViewModel);
            InvalidateAll(false);
            e.Handled = true;
        }

        private void BeginPan(PlotView view, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ChangedButton != System.Windows.Input.MouseButton.Left &&
                e.ChangedButton != System.Windows.Input.MouseButton.Right) return;
            double cap = Math.Max(5, (DataContext as MainViewModel)?.TimeWindowSec ?? 120);
            _winSpanSec = _winSpanSec > 1 ? _winSpanSec : (_xSpanSec > 1 ? _xSpanSec : cap);
            _dragLag0 = _winLagSec > 0 ? _winLagSec : 0;
            _dragSpan0 = _winSpanSec;
            _dragX0 = e.GetPosition(view).X;
            _userPanning = true;
            view.CaptureMouse();
            e.Handled = true;
        }

        private void MovePan(PlotView view, System.Windows.Input.MouseEventArgs e)
        {
            if (!_userPanning) return;
            var area = view.ActualModel?.PlotArea;
            if (area is null) return;
            double plotWidth = area.Value.Width;
            if (plotWidth <= 1) return;
            double dx = e.GetPosition(view).X - _dragX0;
            var last = LiveLastSec();
            // 往右拖 = 想看更早的数据 = 落后更多秒
            double lag = _dragLag0 + dx / plotWidth * _dragSpan0;
            lag = Math.Clamp(lag, 0, Math.Max(0, last - 5));
            _winLagSec = lag;
            ApplyFollowWindow((DataContext as MainViewModel)?.GetTrendSnapshot() ?? Array.Empty<TrendPoint>(), DataContext as MainViewModel);
            InvalidateAll(false);
            e.Handled = true;
        }

        private void EndPan(PlotView view, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!_userPanning) return;
            _userPanning = false;
            view.ReleaseMouseCapture();
            // 不回到最新：保留这次拖出来的「落后量」，窗口继续按这个位置往前滑。
            e.Handled = true;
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
                // 历史文件一律手动加载：本页没选过文件就给"请选择历史 CSV 文件"，不自动挑。
                await LoadHistoryAsync(_historyPath);
            }
        }

        private async void BtnChooseHistory_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = Localization.Lang.Pick("选择历史曲线 CSV 文件", "Select a history CSV file"),
                Filter = Localization.Lang.Pick("CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                                                "CSV files (*.csv)|*.csv|All files (*.*)|*.*"),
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
            // 时间原点固定成这段实时数据的第一个点，从此不再重算：
            // 缓冲裁掉最老的点时只丢点、不改坐标，x 永远是 0 往上涨，不会跳成负数，也不会把曲线整段左移。
            if (points.Length > 0 && (!_liveOriginTimestamp.HasValue || _liveOriginTimestamp.Value > points[0].Ts))
                _liveOriginTimestamp = Math.Min(_liveOriginTimestamp ?? points[0].Ts, points[0].Ts);
            if (points.Length == 0) _liveOriginTimestamp = null;

            // 不再按 last - 120s 切片：把内存缓冲全量灌进去，放大回看才看得到 0 秒往后的老数据。
            UpdateSeries(points, _liveOriginTimestamp);
            ApplyFollowWindow(points, vm);

            var status = string.IsNullOrEmpty(vm?.TrendSourceBrief)
                ? Localization.Lang.Pick("等待实时数据", "Waiting for live data")
                : vm!.TrendSourceBrief;
            var en = Localization.Lang.IsEnglish;
            var started = _liveOriginTimestamp.HasValue
                ? " · " + (en ? "start " : "开始 ") +
                  DateTimeOffset.FromUnixTimeMilliseconds(_liveOriginTimestamp.Value).ToLocalTime().ToString("HH:mm:ss")
                : "";
            TbSourceInfo.Text = $"{status} · {points.Length} {(en ? "pts" : "点")}{started}";
            UpdateEmptyHint();
        }

        /// <summary>
        /// 跟随窗口：窗口右端永远贴着最新数据，左端 = 最新 - 宽度。
        /// 宽度默认是 TimeWindowSec（数据不足时从 0 开始长）；一旦操作员滚轮缩放过，
        /// 就沿用他选的宽度继续往前滑——缩放和跟随互不影响。只有按住拖动的那一下暂停。
        /// </summary>
        private void ApplyFollowWindow(IReadOnlyList<TrendPoint> points, MainViewModel? vm)
        {
            if (points.Count == 0) return;
            var origin = _liveOriginTimestamp ?? points[0].Ts;
            var lastSec = (points[^1].Ts - origin) / 1000.0;
            var cap = Math.Max(5.0, vm?.TimeWindowSec ?? 120);

            double span = _winSpanSec > 1 ? _winSpanSec : cap;
            double lag = _winLagSec > 0 ? _winLagSec : 0;

            double min, max;
            if (lastSec <= span + lag)
            {
                // 数据还没铺满一个窗口：从左端 0 开始长。
                min = 0;
                max = Math.Max(lastSec, 1.0);
            }
            else
            {
                // 右端 = 最新 - 落后量，窗口继续随数据前进（拖完之后不会跳回原位）。
                max = lastSec - lag;
                min = Math.Max(0, max - span);
            }

            _syncingAxes = true;
            try
            {
                for (int i = 0; i < _xAxes.Length; i++)
                {
                    var axis = _xAxes[i];
                    if (axis is null) continue;
                    // 直接钉住视图范围（不再 Reset+Zoom，避免 OxyPlot 内部再插一脚、轴跑飞）。
                    axis.Minimum = Math.Max(0, min);
                    axis.Maximum = max;
                    UpdateEndLabels(i, Math.Max(0, min), max);
                }
                _xSpanSec = Math.Max(0, max - min);
            }
            finally
            {
                _syncingAxes = false;
            }
            foreach (var model in _models) model?.InvalidatePlot(false);
        }

        /// <summary>
        /// 十字光标的提示文字：Y 值 + 相对秒 + 这组数据的起点钟点，三者对齐后就能换算出真实时刻。
        /// 起点固定（_liveOriginTimestamp），刷新时重写一次成本很低。
        /// </summary>
        private void ApplyTrackerFormat(long origin)
        {
            _trackerOrigin = origin;
            string startClock = origin > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(origin).ToLocalTime().ToString("HH:mm:ss")
                : "--:--:--";
            for (int i = 0; i < _series.Length; i++)
            {
                var s = _series[i];
                if (s is null) continue;
                string unit = i == 0 ? "bar" : i == 1 ? "L/min" : "℃";
                s.TrackerFormatString = "{4:0.###} " + unit + "\n+{2:0.0} s（起点 " + startClock + "）";
            }
        }

        /// <summary>
        /// 点击图表时取最近的点，自己拼好提示文字（值 + 相对秒 + 换算后的真实时刻）再显示。
        /// 返回 false 表示这次点击没命中曲线，交给 OxyPlot 自己处理。
        /// </summary>
        private bool ShowCustomTracker(PlotView view, int ch)
        {
            var series = _series[ch];
            if (series is null) return false;
            var p = System.Windows.Input.Mouse.GetPosition(view);
            TrackerHitResult? hit;
            try { hit = series.GetNearestPoint(new ScreenPoint(p.X, p.Y), false); }
            catch { return false; }
            if (hit is null) return false;
            hit.Text = BuildTrackerText(ch, hit.DataPoint.X, hit.DataPoint.Y);
            view.ShowTracker(hit);
            _trackerHideTimer.Stop();      // 重新计时：每次点击都只亮 2 秒
            _trackerHideTimer.Start();
            return true;
        }

        /// <summary>收起三个图表上可能残留的提示框（点击后限时显示，非长期停留）。</summary>
        private void HideTrackers()
        {
            _trackerHideTimer.Stop();
            foreach (var view in new[] { PressureChart, FlowChart, TemperatureChart })
            {
                try { view.HideTracker(); } catch { /* 未显示时会抛，忽略 */ }
            }
        }

        private string BuildTrackerText(int ch, double xSec, double yValue)
        {
            string unit = ch == 0 ? "bar" : ch == 1 ? "L/min" : "℃";
            string clock = _trackerOrigin > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(_trackerOrigin + (long)Math.Round(xSec * 1000.0))
                    .ToLocalTime().ToString("HH:mm:ss")
                : "--:--:--";
            // 悬停只看数值与时刻，不再加“时间”这种单字前缀（中英都不需要）。
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:0.###} {1}\n{2}（+{3:0.0} s）", yValue, unit, clock, xSec);
        }

        private static TextAnnotation MakeEndLabel(OxyPlot.HorizontalAlignment align) => new()
        {
            Text = "",
            TextPosition = new DataPoint(0, 0),
            TextHorizontalAlignment = align,
            TextVerticalAlignment = OxyPlot.VerticalAlignment.Top,
            FontSize = 11,
            Stroke = OxyColors.Undefined,
            TextColor = OxyColor.FromArgb(160, 90, 90, 90),
        };

        /// <summary>
        /// 把视图左右两端的真实时刻贴到图上（左上 = 起点，右上 = 止点）。
        /// 跨度超过 24 小时才带日期，否则只给 HH:mm:ss。
        /// </summary>
        private void UpdateEndLabels(int index, double xmin, double xmax)
        {
            var left = _endStart[index];
            var right = _endStop[index];
            if (left is null || right is null) return;
            if (!double.IsFinite(xmin) || !double.IsFinite(xmax) || xmax <= xmin) return;
            var yAxis = _yAxes[index];
            double top = yAxis?.ActualMaximum ?? double.NaN;
            double bottom = yAxis?.ActualMinimum ?? double.NaN;
            if (!double.IsFinite(top) || !double.IsFinite(bottom)) return;
            double y = top - Math.Max(1e-9, (top - bottom) * 0.03);
            var span = xmax - xmin;
            // 两端只贴绝对时刻，前面不再加“起 / 止”单字。
            left.Text = ClockText(xmin, span);
            right.Text = ClockText(xmax, span);
            left.TextPosition = new DataPoint(xmin, y);
            right.TextPosition = new DataPoint(xmax, y);
        }

        private string ClockText(double xSec, double spanSec)
        {
            if (_trackerOrigin <= 0) return "--:--:--";
            var t = DateTimeOffset.FromUnixTimeMilliseconds(_trackerOrigin + (long)Math.Round(xSec * 1000.0)).ToLocalTime();
            return spanSec > 86400 ? t.ToString("MM-dd HH:mm") : t.ToString("HH:mm:ss");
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
            var origin = originOverride ?? (points.Count > 0 ? points[0].Ts : 0);
            ApplyTrackerFormat(origin);
            if (points.Count < 2)
            {
                FillSeries(_series[0], points, 0, point => point.Pressure);
                FillSeries(_series[1], points, 0, point => point.Flow);
                FillSeries(_series[2], points, 0, point => point.Temperature);
                ClearYRange();
                InvalidateAll(true);
                return;
            }

            var origin2 = originOverride ?? points[0].Ts;
            FillSeries(_series[0], points, origin2, point => point.Pressure);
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
            _userPanning = false;
            _winSpanSec = 0;      // 0 = 回到默认窗口宽度（TimeWindowSec）
            _winLagSec = 0;       // 0 = 贴着最新数据
            _syncingAxes = true;
            try
            {
                foreach (var axis in _xAxes)
                {
                    if (axis is null) continue;
                    axis.Minimum = 0;
                    axis.Maximum = double.NaN;
                }
            }
            finally
            {
                _syncingAxes = false;
            }
            if (RbLive.IsChecked == true) ApplyFollowWindow((DataContext as MainViewModel)?.GetTrendSnapshot() ?? Array.Empty<TrendPoint>(), DataContext as MainViewModel);
            InvalidateAll(true);
        }

        /// <summary>切换语言后重刷轴标题、来源说明与空态提示（这些都是代码拼出来的）。</summary>
        public void RefreshLang()
        {
            var timeTitle = string.Empty;   // 横轴不再放“时间”字样，中英都留空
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

