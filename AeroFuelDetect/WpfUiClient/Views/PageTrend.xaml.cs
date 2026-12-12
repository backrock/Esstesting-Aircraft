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
    ///   - 曲线全部自绘（Canvas 手画坐标轴、刻度、折线、提示框），不依赖任何第三方图表控件；
    ///     滚轮缩放 / 按住拖动平移也由本页自己算。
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

        // ---- 自绘页的缩放 / 平移（滚轮缩放、左键拖动平移、右键复位、单击读数）----
        private bool _zoomMode;             // true = 已被人为缩放/平移，窗口由下面两个值决定；false = 自动跟随
        private long _viewStartTs;          // 人选定窗口的起点时间戳
        private long _viewSpanMs;           // 人选定窗口的跨度
        private long _curStartTs;           // 本次绘制实际用的窗口（滚轮以它为基准）
        private long _curSpanMs;
        private long _viewLagMs;            // 窗口右端落后最新数据多少毫秒：拖完保持这个落差继续往前滑，不跳回
        private long _dataFirstTs, _dataLastTs;
        private bool _dragging;
        private bool _clickMoved;           // 这次按下后有拖动位移：用来区分「拖动」和「点一下看数值」
        private Point _dragLast;
        private double _dragDownX;
        private long _dragStartTs;
        private long _dragSpanMs;
        private List<TrendPoint>? _lastSeries;   // 最近一次绘制的数据，点击取值用

        // 点击读数（自绘页的“提示框”）：显示约 1 秒后自己消失
        private int _probeChan = -1;
        private long _probeTs;
        private double _probeVal;
        private DateTime _probeHideAt = DateTime.MinValue;
        private readonly DispatcherTimer _probeTimer;

        // ---- 跨页面存活的状态（每次导航都会新建 PageTrend，靠它们恢复）----
        private static int s_chan;          // 0 压力 / 1 温度 / 2 流量 / 3 全部
        private static bool s_live = true;  // 默认实时采集；历史文件必须由操作员手动选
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

        // 三条系列色走主题令牌（Canvas 是代码手绘，拿不到 DynamicResource，按 key 取）；
        // 网格 / 轴线这种图表叠加色主题库暂无对应令牌，仍留原值。
        private Brush PressureBrush => AeroFuelDetect.Themes.ThemeBrushes.Get("Blue.Series.Brush");
        private Brush TempBrush => AeroFuelDetect.Themes.ThemeBrushes.Get("Red.Series.Brush");
        private Brush FlowBrush => AeroFuelDetect.Themes.ThemeBrushes.Get("Green.Series.Brush");
        private Brush GridBrush => AeroFuelDetect.Themes.ThemeBrushes.Get("ChartGrid.Line.Brush");
        private Brush AxisBrush => AeroFuelDetect.Themes.ThemeBrushes.Get("ChartAxis.Text.Brush");

        public PageTrend()
        {
            // XAML 里给默认单选按钮置 IsChecked 会触发 Checked 事件，
            // 那时后面的控件还没建出来（RbLive 为 null），SaveState 会把 s_live 写成 false。
            // 所以先压住事件，等控件全部建好、RestoreState 再按静态状态恢复。
            _suppress = true;
            InitializeComponent();
            _repaint = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _repaint.Tick += (_, _) => RedrawIfChanged();
            _probeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _probeTimer.Tick += (_, _) =>
            {
                _probeTimer.Stop();
                _probeChan = -1;
                _probeHideAt = DateTime.MinValue;
                Redraw();      // 到点就重绘一遍，把读数框和十字线抹掉
            };
            RestoreState();
            AxisSync.Changed += OnAxisChanged;
            Loaded += async (_, _) =>
            {
                // 勾选状态以静态字段为准再同步一次：构造期 DataContext 还没挂上，
                // 只靠构造函数里的 RestoreState 有时会被后续布局/事件覆盖回默认值。
                _suppress = true;
                CbAuto.IsChecked = s_auto;
                // 数据源再按静态状态钉一次：默认实时，只有操作员亲手选过历史才恢复历史。
                RbLive.IsChecked = s_live;
                RbHist.IsChecked = !s_live;
                _suppress = false;
                if (!_axisLoaded) LoadAxisRange();
                _repaint.Start();
                SizeChanged += OnSizeChanged;
                BindChartMouse();
                // 历史文件一律手动加载：不自动挑文件、不进历史模式，空着就给“请选择历史 CSV 文件”。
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

            // 记住"是不是用户亲手选的"：选了历史就保持历史，别被自动逻辑改回实时。
            _userPick = s_userPick;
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
            // 构造期控件还没建全时不记账，免得把默认值（假）写进静态状态。
            if (RbLive is null || RbHist is null) return;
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

        private void SourceChanged(object sender, RoutedEventArgs e)
        {
            // XAML sets the default radio before the page is loaded; that is not a pick.
            if (_suppress || !IsLoaded) return;
            _userPick = true;
            SaveState();
            // 切到「历史文件」不自动加载任何文件，等操作员点「选择历史文件…」。
            Redraw();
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
                // 不能只保留“最近 120 秒”了：放大/平移要能回看更早的点，所以整段交给绘制层，
                // 由 SeriesWindow + PlotLine 只画窗口内的部分。
                series = new List<TrendPoint>(points.Length);
                series.AddRange(points);
            }
            else
            {
                series = _hist;
            }
            _lastSeries = series;   // 点击读数要用到当前这批点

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
            string src = vm?.TrendSourceBrief ?? "";
            var en = Localization.Lang.IsEnglish;
            if (IsLive)
            {
                string via = linked
                    ? (en ? "Live" : "实时采集")
                    : (en ? "Live (device offline - showing the last frame)" : "实时采集（下位机未在线，显示最后一帧）");
                SrcInfo.Text = "　|　" + via + (string.IsNullOrEmpty(src) ? "" : "\n" + src)
                    + (string.IsNullOrEmpty(vm?.ModbusSimulateText) ? "" : "\n" + vm!.ModbusSimulateText);

                int win = vm?.TimeWindowSec ?? 120;
                // 底部只留一行：点数 + 窗口 + 数据源摘要（设备明细/raw/逐通道工程量不再往这里堆）。
                Foot.Text = string.Format(CultureInfo.InvariantCulture,
                    "live  {0} pts  window {1} s  |  {2}",
                    series.Count, win,
                    string.IsNullOrEmpty(src) ? (en ? "source unknown" : "数据源未知") : src);
                Foot.Text += _zoomMode
                    ? (en ? "   [zoomed " + (_curSpanMs / 1000.0).ToString("0.#") + " s, right-click to reset]"
                          : "   [已缩放 " + (_curSpanMs / 1000.0).ToString("0.#") + " s，右键复位]")
                    : (en ? "   wheel = zoom, drag = pan" : "   滚轮缩放 / 左键拖动平移");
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

        private void SeriesWindow(List<TrendPoint> series, out long startTs, out long spanMs, bool ignoreZoom = false)
        {
            long firstTs = series[0].Ts;
            long lastTs = series[series.Count - 1].Ts;
            spanMs = Math.Max(1, lastTs - firstTs);
            var vm = DataContext as MainViewModel;
            if (IsLive && vm != null)
            {
                // 弹性窗口：先随数据从 0 长到窗口上限（TimeWindowSec），到顶后宽度固定、整体右移。
                long cap = (long)Math.Max(10, vm.TimeWindowSec) * 1000L;
                spanMs = Math.Min(cap, Math.Max(spanMs, 1000L));
            }
            startTs = IsLive ? lastTs - spanMs : firstTs;

            // 缩放只改窗口宽度；拖动改的是「落后最新多少秒」。两者都不让窗口停住：
            // 拖动松手后窗口保持这个落差继续往前滑，不会跳回原位置。
            if (!ignoreZoom && _zoomMode && _viewSpanMs > 0)
            {
                spanMs = Math.Min(_viewSpanMs, Math.Max(1000L, lastTs - firstTs));
                startTs = _dragging ? _viewStartTs : lastTs - _viewLagMs - spanMs;
                if (startTs < firstTs) startTs = firstTs;
                if (startTs + spanMs > lastTs) startTs = Math.Max(firstTs, lastTs - spanMs);
            }

            if (ignoreZoom) return;   // 小看板用不到主图的窗口基准
            _dataFirstTs = firstTs;
            _dataLastTs = lastTs;
            _curStartTs = startTs;
            _curSpanMs = spanMs;
        }

        /// <summary>画网格 + 左侧刻度 + 底部时间刻度。</summary>
        private void DrawFrame(Canvas c, double left, double top, double plotW, double plotH,
                               double mn, double mx, string fmt, long spanMs, bool yLabels, long startTs)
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
                // 两端贴真实时刻（带日期看需要），中间只给「多久」——这是自绘画布，可以自由混排。
                bool leftEnd = i == 0, rightEnd = i == 4;
                var t = new TextBlock
                {
                    Text = TimeTickLabel(spanMs, i, startTs),
                    FontSize = 11,
                    Foreground = AxisBrush,
                    Width = leftEnd || rightEnd ? 84 : 54,
                    TextAlignment = leftEnd ? TextAlignment.Left
                                  : rightEnd ? TextAlignment.Right
                                  : TextAlignment.Center
                };
                Canvas.SetLeft(t, leftEnd ? x
                                   : rightEnd ? x - 84
                                   : x - 27);
                Canvas.SetTop(t, top + plotH + 4);
                c.Children.Add(t);
            }
        }

        /// <summary>不带起点时间的重载：只用于自检等场景，等价于起点为 1970 基准。</summary>
        internal static string TimeTickLabel(long spanMs, int index) => TimeTickLabel(spanMs, index, 0);

        /// <summary>
        /// 时间轴刻度（自绘画布，允许混排）：两端贴真实时刻，中间只给「从开始过了多久」。
        /// 跨度 ≤150 秒：全秒数，左端给起点钟点；
        /// ≤10 分钟：中间 分:秒；≤24 小时：中间 时:分（跨整点自然显示几点）；
        /// >24 小时：两端带日期。
        /// </summary>
        internal static string TimeTickLabel(long spanMs, int index, long startTs)
        {
            double elapsedMs = spanMs * index / 4.0;
            double seconds = elapsedMs / 1000.0;
            if (spanMs <= 150_000L)
            {
                if (index == 0)
                {
                    var start = DateTimeOffset.FromUnixTimeMilliseconds(startTs).ToLocalTime();
                    return start.ToString("HH:mm:ss");
                }
                string format = spanMs % 4000 == 0 ? "0" : "0.#";
                return seconds.ToString(format, CultureInfo.InvariantCulture) + "s";
            }

            long absMs = startTs + (long)Math.Round(elapsedMs);
            var when = DateTimeOffset.FromUnixTimeMilliseconds(absMs).ToLocalTime();
            bool atEnd = index == 0 || index == 4;
            if (spanMs > 24L * 3600 * 1000) return when.ToString(atEnd ? "MM-dd HH:mm" : "HH:mm");
            if (atEnd) return when.ToString("HH:mm:ss");
            if (spanMs <= 600_000L)
                return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", (int)(seconds / 60), (int)(seconds % 60));
            return when.ToString("HH:mm");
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
                if (p.Ts < startTs || p.Ts > startTs + spanMs) continue;   // 只画窗口内的点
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

        // ===================== 自绘页缩放 / 平移 =====================
        private const double PlotLeft = 64, PlotRight = 14;   // 与 DrawSingle / DrawStacked 的左边距、右边距一致

        private void BindChartMouse()
        {
            if (ChartCanvas is null) return;
            ChartCanvas.PreviewMouseWheel -= ChartCanvas_PreviewMouseWheel;
            ChartCanvas.PreviewMouseWheel += ChartCanvas_PreviewMouseWheel;
            ChartCanvas.MouseLeftButtonDown -= ChartCanvas_MouseLeftButtonDown;
            ChartCanvas.MouseLeftButtonDown += ChartCanvas_MouseLeftButtonDown;
            ChartCanvas.MouseMove -= ChartCanvas_MouseMove;
            ChartCanvas.MouseMove += ChartCanvas_MouseMove;
            ChartCanvas.MouseLeftButtonUp -= ChartCanvas_MouseLeftButtonUp;
            ChartCanvas.MouseLeftButtonUp += ChartCanvas_MouseLeftButtonUp;
            ChartCanvas.MouseRightButtonUp -= ChartCanvas_MouseRightButtonUp;
            ChartCanvas.MouseRightButtonUp += ChartCanvas_MouseRightButtonUp;   // 右键单击 = 复位（比双击稳，不会误触发）
        }

        /// <summary>当前要画的数据：实时取缓冲，历史取已载入的 CSV。</summary>
        private List<TrendPoint> CurrentSeries()
        {
            var vm = DataContext as MainViewModel;
            if (IsLive && vm != null)
            {
                var points = vm.GetTrendSnapshot();
                return new List<TrendPoint>(points);
            }
            return _hist;
        }

        /// <summary>未缩放时的默认窗口宽度（毫秒）：取 120 秒与数据全长里较小的那个。</summary>
        private long DefaultSpanMs()
        {
            long dataSpan = Math.Max(1000L, _dataLastTs - _dataFirstTs);
            var vm = DataContext as MainViewModel;
            long cap = (long)Math.Max(10, vm?.TimeWindowSec ?? 120) * 1000L;
            return Math.Min(cap, dataSpan);
        }

        private double ChartPlotWidth()
        {
            double w = ChartCanvas?.ActualWidth ?? 0;
            return w - PlotLeft - PlotRight;
        }

        /// <summary>把 (x 像素) 换算成窗口内的相对位置 0~1。</summary>
        private double ChartFrac(double x)
        {
            double plotW = ChartPlotWidth();
            if (plotW < 40) return 0.5;
            double f = (x - PlotLeft) / plotW;
            return f < 0 ? 0 : f > 1 ? 1 : f;
        }

        private void ClampView(ref long start, ref long span)
        {
            long maxSpan = Math.Max(2000L, _dataLastTs - _dataFirstTs);
            if (span < 2000L) span = 2000L;
            if (span > maxSpan) span = maxSpan;
            if (start + span > _dataLastTs) start = _dataLastTs - span;
            if (start < _dataFirstTs) start = _dataFirstTs;
        }

        /// <summary>滚轮缩放时间轴：以鼠标位置为中心放大/缩小；第一次滚轮以「当前窗口」或默认 120 秒为基准。</summary>
        private void ChartCanvas_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            if (_dataLastTs <= _dataFirstTs) return;
            long span = _viewSpanMs > 0 ? _viewSpanMs : DefaultSpanMs();
            long start = _viewSpanMs > 0
                ? _dataLastTs - _viewLagMs - _viewSpanMs
                : _dataFirstTs;
            if (start < _dataFirstTs) start = _dataFirstTs;
            double frac = ChartFrac(e.GetPosition(ChartCanvas).X);
            long anchor = start + (long)(span * frac);

            double factor = e.Delta > 0 ? 0.8 : 1.25;    // 上滚放大，下滚缩小
            long newSpan = (long)Math.Round(span * factor);
            long newStart = anchor - (long)(newSpan * frac);
            ClampView(ref newStart, ref newSpan);

            _zoomMode = true;
            _viewSpanMs = newSpan;
            _viewLagMs = Math.Max(0, _dataLastTs - (newStart + newSpan));
            _viewStartTs = newStart;
            Redraw();
            e.Handled = true;
        }

        private void ChartCanvas_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_dataLastTs <= _dataFirstTs) return;
            _dragging = true;
            _clickMoved = false;
            _dragLast = e.GetPosition(ChartCanvas);
            _dragDownX = _dragLast.X;
            _dragStartTs = _curSpanMs > 0 ? _curStartTs : _dataFirstTs;
            _dragSpanMs = _curSpanMs > 0 ? _curSpanMs : DefaultSpanMs();
            ChartCanvas.CaptureMouse();
        }

        private void ChartCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (!_dragging) return;
            var p = e.GetPosition(ChartCanvas);
            double dx = p.X - _dragDownX;      // 相对按下的总位移（用增量会和起点叠加，导致跳）
            if (Math.Abs(dx) > 3) _clickMoved = true;
            if (Math.Abs(dx) < 1) return;
            double plotW = ChartPlotWidth();
            if (plotW < 40) return;

            // 拖动方向和时间轴相反：往右拖 = 看更早的数据
            long start = _dragStartTs - (long)(dx / plotW * _dragSpanMs);
            long span = _dragSpanMs;
            ClampView(ref start, ref span);

            _zoomMode = true;
            _viewStartTs = start;
            _viewSpanMs = span;
            Redraw();
        }

        private void ChartCanvas_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            ChartCanvas.ReleaseMouseCapture();

            if (_clickMoved)
            {
                // 拖完记住「落后最新多少秒」，窗口保持这个落差继续往前滑（不会跳回原位）
                _viewLagMs = Math.Max(0, _dataLastTs - (_viewStartTs + _viewSpanMs));
                _zoomMode = true;
            }
            else
            {
                ShowProbePoint(e.GetPosition(ChartCanvas));   // 只是点一下：显示当前值，1 秒后自动收起
            }
            Redraw();
        }

        /// <summary>点一下画布：找出时间上最近的点，记下值和时间，交给重绘去画十字线 + 读数框。</summary>
        private void ShowProbePoint(Point p)
        {
            if (_dataLastTs <= _dataFirstTs || _curSpanMs <= 0) return;
            var series = _lastSeries;
            if (series is null || series.Count < 2) return;

            double plotW = ChartPlotWidth();
            if (plotW < 40) return;

            const double top1 = 16, bottom1 = 28, leftS = 64, rightS = 14, topS = 8, bottomS = 26, gap = 8;
            int chan;
            if (RbAll?.IsChecked == true)
            {
                double bandH = (ChartCanvas.ActualHeight - topS - bottomS - gap * 2) / 3.0;
                if (bandH < 24) return;
                int idx = (int)Math.Floor((p.Y - topS) / (bandH + gap));
                if (idx < 0) idx = 0;
                if (idx > 2) idx = 2;
                chan = idx == 0 ? 0 : idx == 1 ? 2 : 1;   // 上压力 / 中流量 / 下温度
                if (p.X < leftS || p.X > leftS + plotW) return;
            }
            else
            {
                double plotH = ChartCanvas.ActualHeight - top1 - bottom1;
                if (p.Y < top1 || p.Y > top1 + plotH) return;
                if (p.X < leftS || p.X > leftS + plotW) return;
                chan = RbT?.IsChecked == true ? 1 : RbF?.IsChecked == true ? 2 : 0;
            }

            Func<TrendPoint, double> sel = chan == 1 ? s => s.Temperature
                : chan == 2 ? s => s.Flow : s => s.Pressure;

            long start = _curStartTs, span = _curSpanMs;
            double frac = (p.X - leftS) / plotW;
            long targetTs = start + (long)(span * frac);
            TrendPoint? best = null;
            long bestDiff = long.MaxValue;
            foreach (var pt in series)
            {
                if (pt.Ts < start || pt.Ts > start + span) continue;
                long d = Math.Abs(pt.Ts - targetTs);
                if (d < bestDiff) { bestDiff = d; best = pt; }
            }
            if (best is null) return;

            _probeChan = chan;
            _probeTs = best.Ts;
            _probeVal = sel(best);
            _probeHideAt = DateTime.Now;      // 计时从这一刻起
            _probeTimer.Stop();
            _probeTimer.Start();
        }


        private void ChartCanvas_MouseRightButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _zoomMode = false;
            _viewSpanMs = 0;
            _viewLagMs = 0;
            _probeChan = -1;
            Redraw();
            e.Handled = true;
        }

        /// <summary>画「点击读数」：十字线 + 数值/时刻文本框。约 1 秒后由计时器清掉。</summary>
        private void DrawProbe(Canvas c, double left, double top, double plotW, double plotH,
                               double mn, double mx, string fmt, string unit, int chan,
                               long startTs, long spanMs)
        {
            if (_probeChan != chan) return;
            if (_probeTs < startTs || _probeTs > startTs + spanMs) return;

            double x = left + (_probeTs - startTs) / (double)spanMs * plotW;
            double y = top + plotH * (1 - (_probeVal - mn) / (mx - mn));

            // 十字线用主题轴色，压到 45% 透明度：深色下不会发亮，浅色下也不抢曲线。
            var guide = new SolidColorBrush(
                AeroFuelDetect.Themes.ThemeBrushes.GetColor("ChartAxis.Text.Brush") ?? Colors.Transparent) { Opacity = 0.45 };
            c.Children.Add(new Line { X1 = x, X2 = x, Y1 = top, Y2 = top + plotH, Stroke = guide, StrokeThickness = 1 });
            if (y >= top && y <= top + plotH)
                c.Children.Add(new Line { X1 = left, X2 = left + plotW, Y1 = y, Y2 = y, Stroke = guide, StrokeThickness = 1 });

            var clock = DateTimeOffset.FromUnixTimeMilliseconds(_probeTs).ToLocalTime();
            double rel = (_probeTs - startTs) / 1000.0;
            string head = _probeVal.ToString(fmt, CultureInfo.InvariantCulture) + " " + unit;
            string tail = clock.ToString("HH:mm:ss") + "  (+" + rel.ToString("0.0", CultureInfo.InvariantCulture) + " s)";

            var box = new Border
            {
                Background = AeroFuelDetect.Themes.ThemeBrushes.Get("Card.Background.Brush"),
                BorderBrush = AeroFuelDetect.Themes.ThemeBrushes.Get("Divider.Line.Brush"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 4, 6, 4),
                Child = new TextBlock
                {
                    Text = head + "\n" + tail,
                    FontSize = 11,
                    Foreground = AeroFuelDetect.Themes.ThemeBrushes.Get("Primary.Text.Brush")
                }
            };
            box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double bw = box.DesiredSize.Width, bh = box.DesiredSize.Height;
            // 值超出纵轴量程时 y 会落到画布外，指示框要拉回可见区域，否则整块看不见。
            double yAnchor = Math.Min(Math.Max(y, top + 10), top + plotH - 10);
            double bx = x + 10, by = yAnchor - bh - 8;
            if (bx + bw > left + plotW) bx = x - bw - 10;
            if (bx < left) bx = left;
            if (by < top) by = yAnchor + 10;
            if (by + bh > top + plotH) by = top + plotH - bh;
            Canvas.SetLeft(box, bx);
            Canvas.SetTop(box, by);
            c.Children.Add(box);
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
                      chan == 1 ? "0" : chan == 2 ? "0.0" : "0.##", spanMs, true, startTs);
            PlotLine(ChartCanvas, series, sel, brush, left, top, plotW, plotH, mn, mx, startTs, spanMs);
            DrawProbe(ChartCanvas, left, top, plotW, plotH, mn, mx,
                      chan == 1 ? "0" : chan == 2 ? "0.0" : "0.##", unit, chan, startTs, spanMs);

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
                          bands[i].chan == 1 ? "0" : bands[i].chan == 2 ? "0.0" : "0.##", spanMs, true, startTs);
                PlotLine(ChartCanvas, series, bands[i].sel, bands[i].brush, left, bandTop, plotW, bandH,
                         mn, mx, startTs, spanMs);
                DrawProbe(ChartCanvas, left, bandTop, plotW, bandH, mn, mx,
                          bands[i].chan == 1 ? "0" : bands[i].chan == 2 ? "0.0" : "0.##",
                          bands[i].unit, bands[i].chan, startTs, spanMs);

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

            SeriesWindow(series, out long startTs, out long spanMs, true);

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
