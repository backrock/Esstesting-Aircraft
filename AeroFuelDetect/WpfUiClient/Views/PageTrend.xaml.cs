using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// Pressure / temperature / flow trend.
    ///
    /// 数据源两种（页面上的「数据源」单选）：
    ///   live  实时：来自 MainViewModel 里 500ms 采集的环形缓冲，只取 Modbus TCP 实测值；
    ///   hist  历史：操作员选一个 CSV，由 TrendCsvStore 解析后画出来。
    /// 约定：
    ///   - 曲线只用 Modbus TCP 的工程值；串口（PLC DM）数值不进曲线；
    ///   - 无数据时显示「-- 无数据」（英文模式为 "no data"），不画假线；
    ///   - OxyPlot 的原生交互（右键平移、滚轮缩放）保持不动，本页不接管鼠标。
    /// </summary>
    /// Two data sources:
    ///   live  - the 500 ms acquisition ring buffer inside the view model;
    ///   hist  - a CSV selected by the operator and parsed by the DLL.
    /// 通道选择、数据源、Y 轴自适应、小看板开合 这四个状态放在静态字段里：导航每
    /// 次都会 new 一个新页面，不记住的话来回点一次菜单就全丢（曲线"变没了"、量程
    /// 看着不生效，现场只能重启）。
    /// </summary>
    public partial class PageTrend : Page, Localization.ILangRefresh
    {
        private readonly DispatcherTimer _repaint;
        private readonly List<TrendPoint> _hist = new();
        private string _histSource = "";
        private string _histFile = "";
        private string _histError = "";
        private bool _loadedHist;
        private bool _loadingHist;
        private bool _userPick;        // the operator clicked a data-source radio
        private bool _suppress;        // a source radio is being set by code
        private long _lastPaintTs = long.MinValue;
        private int _lastPaintCount = -1;
        private bool _lastPaintPlc, _lastPaintModbus;
        private int _lastPaintWindow = -1;
        private string _lastPaintSource = "";

        // ---- 跨页面存活的状态（每次导航都会新建 PageTrend，靠它们恢复）----
        private static int s_chan;          // 0 压力 / 1 温度 / 2 流量 / 3 全部
        private static bool s_live;
        private static bool s_userPick;
        private static bool s_auto;
        private static bool s_mini;
        private static double s_miniH = 130.0;   // 小看板每块曲线的高度，拖拽手柄改它，切页保持
        private static string s_selectedHistoryPath = "";
        internal static string SelectedHistoryPath => s_selectedHistoryPath;
        internal static bool IsLiveSelected => s_live;

        internal static void RememberSourceSelection(bool live, string? historyPath = null)
        {
            s_live = live;
            s_userPick = true;
            if (!string.IsNullOrWhiteSpace(historyPath))
                s_selectedHistoryPath = historyPath;
        }

        internal static void RememberAutomaticLiveSelection() => s_live = true;

        internal static bool ShouldAutoSelectLive(MainViewModel? vm) =>
            vm is not null && !s_userPick && !s_live && HasSignal(vm) && (vm.PlcOk || vm.ModbusOk);

        private static readonly Brush PressureBrush = new SolidColorBrush(Color.FromRgb(0x42, 0x85, 0xF4));
        private static readonly Brush TempBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0x5C, 0x5C));
        private static readonly Brush FlowBrush = new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59));
        private static readonly Brush GridBrush = new SolidColorBrush(Color.FromArgb(0x60, 0x80, 0x80, 0x80));
        private static readonly Brush AxisBrush = new SolidColorBrush(Color.FromArgb(0xB0, 0x90, 0x90, 0x90));

        public PageTrend()
        {
            InitializeComponent();
            _repaint = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _repaint.Tick += (_, _) => RedrawIfChanged();
            RestoreState();
            AxisSync.Changed += OnAxisChanged;
            Loaded += async (_, _) =>
            {
                // 勾选状态以静态字段为准再同步一次：构造期 DataContext 还没挂上，
                // 只靠构造函数里的 RestoreState 有时会被后续布局/事件覆盖回默认值。
                _suppress = true;
                CbAuto.IsChecked = s_auto;
                _suppress = false;
                if (!_axisLoaded) LoadAxisRange();
                _repaint.Start();
                SizeChanged += OnSizeChanged;
                if (!_loadedHist) await LoadHistoryAsync(s_selectedHistoryPath);
                Redraw();
            };
            Unloaded += (_, _) =>
            {
                // 离开页面先记账：导航会新建页面，不在这里保存的话，最后一次勾选就丢了。
                SaveState();
                _repaint.Stop();
                SizeChanged -= OnSizeChanged;
                AxisSync.Changed -= OnAxisChanged;
            };
        }

        /// <summary>把上一次离开这个页面时的选择搬回来。</summary>
        private void RestoreState()
        {
            _suppress = true;
            switch (s_chan)
            {
                case 1: RbT.IsChecked = true; break;
                case 2: RbF.IsChecked = true; break;
                case 3: RbAll.IsChecked = true; break;
                default: RbP.IsChecked = true; break;
            }
            if (s_live) RbLive.IsChecked = true; else RbHist.IsChecked = true;
            CbAuto.IsChecked = s_auto;
            _suppress = false;

            if (s_live) _userPick = s_userPick;
            MiniPanel.Visibility = s_mini ? Visibility.Visible : Visibility.Collapsed;
            ApplyMiniHeight();
        }

        /// <summary>按 s_miniH 设三块小曲线的高度（拖拽手柄改的就是这个值）。</summary>
        private void ApplyMiniHeight()
        {
            if (MiniP is null) return;
            MiniP.Height = s_miniH;
            MiniF.Height = s_miniH;
            MiniT.Height = s_miniH;
        }

        private void ThumbMiniResize_DragDelta(object sender, DragDeltaEventArgs e)
        {
            s_miniH = Math.Clamp(s_miniH + e.VerticalChange, 60.0, 340.0);
            ApplyMiniHeight();
            Redraw();
        }

        private void SaveState()
        {
            s_chan = RbAll?.IsChecked == true ? 3
                   : RbT?.IsChecked == true ? 1
                   : RbF?.IsChecked == true ? 2 : 0;
            s_live = IsLive;
            s_userPick = _userPick;
            s_auto = CbAuto?.IsChecked == true;
            s_mini = MiniPanel?.Visibility == Visibility.Visible;
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

        public void RefreshLang()
        {
            // 数据源/底部统计/历史来源这些字是代码拼的，切换语言后重画一遍即可。
            _lastPaintCount = -1;
            if (IsLoaded) Redraw();
        }

        private void RedrawIfChanged()
        {
            var vm = DataContext as MainViewModel;
            var points = IsLive && vm != null ? vm.GetTrendSnapshot() : Array.Empty<TrendPoint>();
            var lastTs = points.Length == 0 ? long.MinValue : points[^1].Ts;
            bool plc = vm?.PlcOk == true;
            bool modbus = vm?.ModbusOk == true;
            int window = vm?.TimeWindowSec ?? 120;
            string source = vm?.TrendSource ?? "";
            if (lastTs == _lastPaintTs && points.Length == _lastPaintCount &&
                plc == _lastPaintPlc && modbus == _lastPaintModbus &&
                window == _lastPaintWindow && source == _lastPaintSource)
                return;

            _lastPaintTs = lastTs;
            _lastPaintCount = points.Length;
            _lastPaintPlc = plc;
            _lastPaintModbus = modbus;
            _lastPaintWindow = window;
            _lastPaintSource = source;
            Redraw();
        }

        // ---------------------------------------------------------------- data
        private bool IsLive => RbLive?.IsChecked == true;

        private async Task LoadHistoryAsync(string? filePath)
        {
            if (_loadingHist) return;
            _loadingHist = true;
            _loadedHist = true;
            BtnChooseHistory.IsEnabled = false;
            try
            {
                if (string.IsNullOrWhiteSpace(filePath)) filePath = Services.TrendCsvStore.Newest();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    _hist.Clear();
                    _histSource = "";
                    _histFile = "";
                    _histError = "";
                    SrcInfo.Text = Localization.Lang.IsEnglish
                        ? "　|　No history curve yet (live data appends one row per second to Ui\\data\\RYCURVE)"
                        : "　|　还没有历史曲线（实时数据每秒存一行到 Ui\\data\\RYCURVE）";
                    return;
                }

                // 历史曲线归 WPF：curve_*.csv、旧工程 8 列 / 17 列、采集会话文件都由 TrendCsvStore 解析。
                var loaded = new List<TrendPoint>();
                var sourceLabel = "";
                var loadErr = "";
                await Task.Run(() =>
                {
                    if (Services.TrendCsvStore.TryLoadAny(filePath, out var pts, out var src, out var err))
                    {
                        loaded = pts;
                        sourceLabel = src;
                    }
                    else
                    {
                        loadErr = err;
                    }
                });
                if (!IsLoaded) return;
                if (loaded.Count < 2)
                {
                    var en = Localization.Lang.IsEnglish;
                    _histError = (en ? "Failed to read the history curve: " : "读取历史曲线失败：") +
                                 (string.IsNullOrWhiteSpace(loadErr)
                                     ? (en ? "unsupported format or not enough valid data" : "文件格式不支持或有效数据不足")
                                     : loadErr);
                    SrcInfo.Text = "　|　" + _histError;
                    return;
                }

                _hist.Clear();
                _hist.AddRange(loaded);
                _histSource = sourceLabel;
                _histFile = filePath;
                _histError = "";
                s_selectedHistoryPath = filePath;
                s_live = false;
            }
            catch (Exception ex)
            {
                var previous = string.IsNullOrEmpty(_histFile)
                    ? ""
                    : (Localization.Lang.IsEnglish ? "; still showing the previously loaded " : "；仍显示上次加载的 ")
                      + System.IO.Path.GetFileName(_histFile);
                _histError = (Localization.Lang.IsEnglish ? "Failed to read the history file: " : "读取历史文件失败：")
                             + ex.Message + previous;
                SrcInfo.Text = "　|　" + _histError;
            }
            finally
            {
                _loadingHist = false;
                BtnChooseHistory.IsEnabled = true;
            }
        }

        private void ChanChanged(object sender, RoutedEventArgs e)
        {
            if (_suppress) return;
            SaveState();
            if (IsLoaded) Redraw();
        }

        // 工程量程：压力、流量的上下限来自「采集参数」页（config\acq_params.json 的
        // channels.pressure.min/max、channels.flow.min/max），进入页面即重读，改完
        // 切回曲线就生效，不需要重启；只有勾了「Y 轴自适应」时这些配置不参与绘制。
        private const double PFallbackLo = 0.0, PFallbackHi = 400.0;   // bar
        private const double TFullLo = -50.0, TFullHi = 300.0;         // ℃
        private const double FFallbackLo = 0.0, FFallbackHi = 20.0;    // L/min

        private double _pLo = PFallbackLo, _pHi = PFallbackHi;
        private double _fLo = FFallbackLo, _fHi = FFallbackHi;
        private bool _axisLoaded;

        private void OnAxisChanged()
        {
            LoadAxisRange();
            if (IsLoaded) Redraw();
        }

        private void LoadAxisRange()
        {            _axisLoaded = true;
            _pLo = PFallbackLo; _pHi = PFallbackHi;
            _fLo = FFallbackLo; _fHi = FFallbackHi;
            try
            {
                string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Modbus", "config", "acq_params.json");
                if (!System.IO.File.Exists(path)) return;
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("channels", out var ch) ||
                    ch.ValueKind != JsonValueKind.Object) return;

                if (ch.TryGetProperty("pressure", out var p) && p.ValueKind == JsonValueKind.Object)
                {
                    double lo = ReadNum(p, "min", _pLo), hi = ReadNum(p, "max", _pHi);
                    if (hi > lo) { _pLo = lo; _pHi = hi; }
                }
                if (ch.TryGetProperty("flow", out var f) && f.ValueKind == JsonValueKind.Object)
                {
                    double lo = ReadNum(f, "min", _fLo), hi = ReadNum(f, "max", _fHi);
                    if (hi > lo) { _fLo = lo; _fHi = hi; }
                }
            }
            catch
            {
                _pLo = PFallbackLo; _pHi = PFallbackHi;
                _fLo = FFallbackLo; _fHi = FFallbackHi;
            }
        }

        private static double ReadNum(JsonElement obj, string name, double fallback)
        {
            return obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
                   v.TryGetDouble(out double d) && double.IsFinite(d) ? d : fallback;
        }

        private void AxisChanged(object sender, RoutedEventArgs e)
        {
            if (_suppress) return;
            SaveState();
            if (IsLoaded) Redraw();
        }

        private async void SourceChanged(object sender, RoutedEventArgs e)
        {
            // XAML sets the default radio before the page is loaded; that is not a pick.
            if (_suppress || !IsLoaded) return;
            _userPick = true;
            SaveState();
            if (!IsLive && !_loadedHist) await LoadHistoryAsync(s_selectedHistoryPath);
            Redraw();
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

            await SelectHistoryFileAsync(dialog.FileName);
        }

        internal async Task SelectHistoryFileAsync(string filePath)
        {
            _suppress = true;
            RbHist.IsChecked = true;
            _suppress = false;
            _userPick = true;
            SaveState();
            _loadedHist = false;
            await LoadHistoryAsync(filePath);
            Redraw();
        }

        private void BtnMini_Click(object sender, RoutedEventArgs e)
        {
            s_mini = !s_mini;
            MiniPanel.Visibility = s_mini ? Visibility.Visible : Visibility.Collapsed;
            if (s_mini) { ApplyMiniHeight(); Redraw(); }
        }

        // ---------------------------------------------------------------- paint
        private void Redraw()
        {
            if (ChartCanvas is null) return;
            var vm = DataContext as MainViewModel;
            bool plcUp = vm != null && vm.PlcOk;
            bool mbUp = vm != null && vm.ModbusOk;
            bool linked = plcUp || mbUp;

            bool hasSignal = HasSignal(vm);

            // 有真实数据且链路在线，才自动从"历史文件"切到"实时采集"（操作员手动选过就不动他）。
            if (vm != null && !_userPick && !IsLive && hasSignal && linked)
            {
                _suppress = true;
                RbLive.IsChecked = true;
                _suppress = false;
                SaveState();
            }

            double w = ChartCanvas.ActualWidth;
            double h = ChartCanvas.ActualHeight;

            List<TrendPoint> series;
            if (IsLive && vm != null)
            {
                var points = vm.GetTrendSnapshot();
                if (points.Length > 0)
                {
                    long windowStart = points[^1].Ts - Math.Max(10, vm.TimeWindowSec) * 1000L;
                    series = new List<TrendPoint>(points.Length);
                    foreach (var point in points)
                        if (point.Ts >= windowStart) series.Add(point);
                }
                else
                {
                    series = new List<TrendPoint>();
                }
            }
            else
            {
                series = _hist;
            }

            if (w >= 80 && h >= 60)
            {
                if (series.Count < 2)
                {
                    ChartCanvas.Children.Clear();
                    EmptyHint.Visibility = Visibility.Visible;
                    EmptyHint.Text = IsLive
                        ? (Localization.Lang.IsEnglish
                            ? "No live data yet - waiting for a 500 ms sample."
                            : "实时采集暂无数据，等待 500 ms 采样。")
                        : string.IsNullOrEmpty(_histError)
                            ? (Localization.Lang.IsEnglish
                                ? "Click “Choose history file…” to load a CSV curve."
                                : "请点「选择历史文件」载入 CSV 曲线。")
                            : _histError;
                }
                else
                {
                    EmptyHint.Visibility = Visibility.Collapsed;
                    ChartCanvas.Children.Clear();
                    if (RbAll?.IsChecked == true) DrawStacked(series, w, h);
                    else DrawSingle(series, w, h);
                }
            }

            DrawMinis(series);
            UpdateTexts(vm, series, linked, mbUp);
        }

        private static bool HasSignal(MainViewModel? vm)
        {
            if (vm == null) return false;
            var snap = vm.GetTrendSnapshot();
            int from = Math.Max(0, snap.Length - 6);
            for (int i = from; i < snap.Length; ++i)
            {
                var pt = snap[i];
                double sum = 0;
                if (double.IsFinite(pt.Pressure)) sum += Math.Abs(pt.Pressure);
                if (double.IsFinite(pt.Temperature)) sum += Math.Abs(pt.Temperature);
                if (double.IsFinite(pt.Flow)) sum += Math.Abs(pt.Flow);
                if (pt.Modules != null)
                {
                    foreach (var kv in pt.Modules)
                        if (double.IsFinite(kv.Value)) sum += Math.Abs(kv.Value);
                }
                if (sum > 1e-6) return true;
            }
            return false;
        }

        private void UpdateTexts(MainViewModel? vm, List<TrendPoint> series, bool linked, bool mbUp)
        {
            string src = vm?.TrendSource ?? "";
            var en = Localization.Lang.IsEnglish;
            if (IsLive)
            {
                string via = linked
                    ? (en ? "Live" : "实时采集")
                    : (en ? "Live (device offline - showing the last frame)" : "实时采集（下位机未在线，显示最后一帧）");
                SrcInfo.Text = "　|　" + via + (string.IsNullOrEmpty(src) ? "" : "\n" + src);

                int win = vm?.TimeWindowSec ?? 120;
                Foot.Text = string.Format(CultureInfo.InvariantCulture,
                    "live  {0} pts  window {1} s  simulate={2}  |  {3}",
                    series.Count, win, vm?.Simulate == true ? "true" : "false",
                    string.IsNullOrEmpty(src) ? (en ? "source unknown" : "数据源未知") : src);
            }
            else
            {
                SrcInfo.Text = "　|　" + (!string.IsNullOrEmpty(_histError)
                    ? _histError
                    : string.IsNullOrEmpty(src)
                        ? (en ? "Choose a history CSV file" : "请选择历史 CSV 文件")
                        : (en ? "History source: " : "历史来源：") + src);
                Foot.Text = en
                    ? string.Format(CultureInfo.InvariantCulture,
                        "{0}  points   source={1}   {2}",
                        series.Count, _histSource, System.IO.Path.GetFileName(_histFile))
                    : string.Format(CultureInfo.InvariantCulture,
                        "{0} 点   来源={1}   {2}",
                        series.Count, _histSource, System.IO.Path.GetFileName(_histFile));
                if (!linked && mbUp)
                {
                    Foot.Text += en
                        ? "   (Ethernet modules are online - switch to Live for current values)"
                        : "   （以太网模块已连上，切到「实时采集」看当前值）";
                }
            }
        }

        // ---- 取某一通道在数据里的实际范围（自适应用）----
        private static bool DataRange(List<TrendPoint> series, Func<TrendPoint, double> sel,
                                      out double mn, out double mx)
        {
            mn = double.MaxValue; mx = double.MinValue;
            foreach (var p in series)
            {
                double v = sel(p);
                if (!double.IsFinite(v)) continue;
                if (v < mn) mn = v;
                if (v > mx) mx = v;
            }
            if (mn > mx) { mn = 0; mx = 1; return false; }
            if (mx - mn < 1e-9) { mx += 0.5; mn -= 0.5; }
            double pad = (mx - mn) * 0.08;
            mn -= pad; mx += pad;
            return true;
        }

        private void RangeFor(int chan, List<TrendPoint> series, out double mn, out double mx)
        {
            Func<TrendPoint, double> sel = chan == 1 ? p => p.Temperature
                : chan == 2 ? p => p.Flow : p => p.Pressure;

            if (CbAuto?.IsChecked == true)
            {
                DataRange(series, sel, out mn, out mx);
                return;
            }
            switch (chan)
            {
                case 1: mn = TFullLo; mx = TFullHi; break;
                case 2: mn = _fLo; mx = _fHi; break;
                default: mn = _pLo; mx = _pHi; break;
            }
        }

        private void SeriesWindow(List<TrendPoint> series, out long startTs, out long spanMs)
        {
            long firstTs = series[0].Ts;
            long lastTs = series[series.Count - 1].Ts;
            spanMs = Math.Max(1, lastTs - firstTs);
            var vm = DataContext as MainViewModel;
            if (IsLive && vm != null) spanMs = Math.Max(10, vm.TimeWindowSec) * 1000L;
            startTs = IsLive ? lastTs - spanMs : firstTs;
        }

        /// <summary>画网格 + 左侧刻度 + 底部时间刻度。</summary>
        private void DrawFrame(Canvas c, double left, double top, double plotW, double plotH,
                               double mn, double mx, string fmt, long spanMs, bool yLabels)
        {
            for (int i = 0; i <= 4; i++)
            {
                double y = top + plotH * i / 4.0;
                c.Children.Add(new Line
                {
                    X1 = left, X2 = left + plotW, Y1 = y, Y2 = y,
                    Stroke = GridBrush, StrokeThickness = 1
                });
                if (!yLabels) continue;
                double v = mx - (mx - mn) * i / 4.0;
                var label = new TextBlock
                {
                    Text = v.ToString(fmt, CultureInfo.InvariantCulture),
                    FontSize = 11,
                    Foreground = AxisBrush,
                    Width = 58,
                    TextAlignment = TextAlignment.Right
                };
                Canvas.SetLeft(label, 0);
                Canvas.SetTop(label, y - 8);
                c.Children.Add(label);
            }
            for (int i = 0; i <= 4; i++)
            {
                double x = left + plotW * i / 4.0;
                var t = new TextBlock
                {
                    Text = TimeTickLabel(spanMs, i),
                    FontSize = 11,
                    Foreground = AxisBrush,
                    Width = 44,
                    TextAlignment = TextAlignment.Center
                };
                Canvas.SetLeft(t, x - 22);
                Canvas.SetTop(t, top + plotH + 4);
                c.Children.Add(t);
            }
        }

        internal static string TimeTickLabel(long spanMs, int index)
        {
            double seconds = spanMs * (index / 4.0) / 1000.0;
            string format = spanMs % 4000 == 0 ? "0" : "0.#";
            return seconds.ToString(format, CultureInfo.InvariantCulture) + "s";
        }

        private void PlotLine(Canvas c, List<TrendPoint> series, Func<TrendPoint, double> sel, Brush brush,
                              double left, double top, double plotW, double plotH,
                              double mn, double mx, long startTs, long spanMs)
        {
            double span = (mx - mn) == 0 ? 1.0 : (mx - mn);
            var segs = new List<List<Point>>();
            var cur = new List<Point>();
            foreach (var p in series)
            {
                if (p.Ts < startTs) continue;
                double v = sel(p);
                if (!double.IsFinite(v))
                {
                    if (cur.Count >= 2) segs.Add(cur);
                    cur = new List<Point>();
                    continue;
                }
                double nx = (p.Ts - startTs) / (double)spanMs;
                // 超出量程的读数不夹在边框上：让它按真实比例跑出画布，由 ClipToBounds 裁掉，
                // 这样"读数超出量程"一眼就能看出来，而不是变成一条贴着顶边的直线。
                double ny = (v - mn) / span;
                cur.Add(new Point(left + nx * plotW, top + plotH * (1 - ny)));
            }
            if (cur.Count >= 2) segs.Add(cur);
            foreach (var pts in segs)
            {
                var poly = new Polyline { Stroke = brush, StrokeThickness = 1.6, SnapsToDevicePixels = true };
                poly.Points = new PointCollection(pts);
                c.Children.Add(poly);
            }
        }

        private void DrawSingle(List<TrendPoint> series, double w, double h)
        {
            const double left = 64, right = 14, top = 16, bottom = 28;
            double plotW = w - left - right;
            double plotH = h - top - bottom;
            if (plotW < 20 || plotH < 20) return;

            int chan = RbT?.IsChecked == true ? 1 : RbF?.IsChecked == true ? 2 : 0;
            string unit = chan == 1 ? "℃" : chan == 2 ? "L/min" : "bar";
            Func<TrendPoint, double> sel = chan == 1 ? p => p.Temperature
                : chan == 2 ? p => p.Flow : p => p.Pressure;
            Brush brush = chan == 1 ? TempBrush : chan == 2 ? FlowBrush : PressureBrush;

            RangeFor(chan, series, out double mn, out double mx);
            SeriesWindow(series, out long startTs, out long spanMs);

            DrawFrame(ChartCanvas, left, top, plotW, plotH, mn, mx,
                      chan == 1 ? "0" : chan == 2 ? "0.0" : "0.##", spanMs, true);
            PlotLine(ChartCanvas, series, sel, brush, left, top, plotW, plotH, mn, mx, startTs, spanMs);

            var axis = new TextBlock { Text = unit, FontSize = 12, Foreground = AxisBrush };
            Canvas.SetLeft(axis, 4);
            Canvas.SetTop(axis, top - 14);
            ChartCanvas.Children.Add(axis);
        }

        /// <summary>
        /// 「全部」= 上压力 / 中流量 / 下温度三条横向分格，各自独立纵轴。
        /// 旧的归一化叠加（三条都压到 0~100%）看不出哪个通道真的在动，已经删掉。
        /// </summary>
        private void DrawStacked(List<TrendPoint> series, double w, double h)
        {
            const double left = 64, right = 14, top = 8, bottom = 26, gap = 8;
            double plotW = w - left - right;
            double plotH = h - top - bottom;
            double bandH = (plotH - gap * 2) / 3.0;
            if (plotW < 20 || bandH < 24) return;

            SeriesWindow(series, out long startTs, out long spanMs);

            var bands = new (int chan, string name, Func<TrendPoint, double> sel, Brush brush, string unit)[]
            {
                (0, "压力", p => p.Pressure, PressureBrush, "bar"),
                (2, "流量", p => p.Flow, FlowBrush, "L/min"),
                (1, "温度", p => p.Temperature, TempBrush, "℃"),
            };

            for (int i = 0; i < bands.Length; i++)
            {
                double bandTop = top + i * (bandH + gap);
                RangeFor(bands[i].chan, series, out double mn, out double mx);

                DrawFrame(ChartCanvas, left, bandTop, plotW, bandH, mn, mx,
                          bands[i].chan == 1 ? "0" : bands[i].chan == 2 ? "0.0" : "0.##", spanMs, true);
                PlotLine(ChartCanvas, series, bands[i].sel, bands[i].brush, left, bandTop, plotW, bandH,
                         mn, mx, startTs, spanMs);

                var tag = new TextBlock
                {
                    Text = bands[i].name + " (" + bands[i].unit + ")",
                    FontSize = 11,
                    Foreground = bands[i].brush,
                    FontWeight = FontWeights.SemiBold
                };
                Canvas.SetLeft(tag, left + 6);
                Canvas.SetTop(tag, bandTop + 2);
                ChartCanvas.Children.Add(tag);
            }
        }

        /// <summary>小看板：三块独立小曲线，各自按自身数据范围画（固定 120 秒窗口）。</summary>
        private void DrawMinis(List<TrendPoint> series)
        {
            if (MiniPanel is null || MiniPanel.Visibility != Visibility.Visible) return;

            DrawMini(MiniP, series, p => p.Pressure, PressureBrush, 0);
            DrawMini(MiniF, series, p => p.Flow, FlowBrush, 2);
            DrawMini(MiniT, series, p => p.Temperature, TempBrush, 1);
        }

        private void DrawMini(Canvas? c, List<TrendPoint> series, Func<TrendPoint, double> sel, Brush brush, int chan)
        {
            if (c is null) return;
            c.Children.Clear();
            double w = c.ActualWidth, h = c.ActualHeight;
            if (w < 20 || h < 20 || series.Count < 2) return;

            double mn, mx;
            // 小看板永远按数据自适应：它的作用是"看这三路现在长什么样"，不是量程尺。
            if (!DataRange(series, sel, out mn, out mx)) { mn = 0; mx = 1; }

            SeriesWindow(series, out long startTs, out long spanMs);

            const double pad = 4;
            double plotW = w - pad * 2, plotH = h - pad * 2;
            for (int i = 0; i <= 2; i++)
            {
                double y = pad + plotH * i / 2.0;
                c.Children.Add(new Line
                {
                    X1 = pad, X2 = pad + plotW, Y1 = y, Y2 = y,
                    Stroke = GridBrush, StrokeThickness = 1
                });
            }
            PlotLine(c, series, sel, brush, pad, pad, plotW, plotH, mn, mx, startTs, spanMs);

            var lo = new TextBlock
            {
                Text = mn.ToString(chan == 1 ? "0" : "0.##", CultureInfo.InvariantCulture),
                FontSize = 9, Foreground = AxisBrush
            };
            Canvas.SetLeft(lo, pad + 2);
            Canvas.SetTop(lo, pad + plotH - 12);
            c.Children.Add(lo);

            var hi = new TextBlock
            {
                Text = mx.ToString(chan == 1 ? "0" : "0.##", CultureInfo.InvariantCulture),
                FontSize = 9, Foreground = AxisBrush
            };
            Canvas.SetLeft(hi, pad + 2);
            Canvas.SetTop(hi, pad);
            c.Children.Add(hi);
        }
    }

    /// <summary>采集参数页保存后广播一次：曲线页重读量程并立即重画（不切页、不重启）。</summary>
    internal static class AxisSync
    {
        public static event Action? Changed;
        public static void Raise() => Changed?.Invoke();
    }
}
