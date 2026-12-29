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
using WpfAppUI.Model;

using WpfAppUI.Controls;
namespace WpfAppUI.Pages
{
    /// <summary>
    /// Pressure / temperature / flow trend.
    ///
    /// 数据源两种（页面上的「数据源」单选）：
    ///   live  实时：来自 AppHost.Trend 里 300ms 采集的环形缓冲（C++ 侧也是 300ms 一帧），只取 Modbus TCP 实测值；
    ///   hist  历史：操作员选一个 CSV，由 TrendCsvService 解析后画出来。
    /// 约定：
    ///   - 曲线只用 Modbus TCP 的工程值；串口（PLC DM）数值不进曲线；
    ///   - 无数据时显示「-- 无数据」（英文模式为 "no data"），不画假线；
    ///   - 曲线全部自绘（Canvas 手画坐标轴、刻度、折线、提示框），不依赖任何第三方图表控件；
    ///     滚轮缩放 / 按住拖动平移也由本页自己算。
    /// </summary>
    /// Two data sources:
    ///   live  - the 300 ms acquisition ring buffer inside the view model;
    ///   hist  - a CSV selected by the operator and parsed by the DLL.
    /// 通道选择、数据源、Y 轴自适应、小看板开合 这些状态是页面自己的实例字段：
    /// 页面实例由 Nav 缓存（同一个 view 只建一次），切页沿用同一实例，状态自然保留，
    /// 不再用 static 字段跨页面存活。
    /// </summary>
    public partial class PageTrend : Page, Localization.ILangRefresh
    {
        private readonly DispatcherTimer _repaint;
        private readonly List<TrendPointModel> _hist = new();
        private string _histSource = "";
        private string _histFile = "";
        private string _histError = "";
        private bool _loadingHist;
        private bool _suppress;        // a source radio is being set by code
        private long _lastPaintTs = long.MinValue;
        private int _lastPaintCount = -1;
        private bool _lastPaintPlc, _lastPaintModbus;
        private int _lastPaintWindow = -1;
        private string _lastPaintSource = "";

        // ---- 自绘页的缩放 / 平移：窗口算术全在 TrendViewport，页面只管手势与重绘 ----
        private readonly TrendViewport _vp = new();
        private bool _dragging;
        private bool _clickMoved;           // 这次按下后有拖动位移：用来区分「拖动」和「点一下看数值」
        private Point _dragLast;
        private double _dragDownX;
        private IReadOnlyList<TrendPointModel>? _lastSeries;   // 最近一次绘制的数据，点击取值用

        // 点击读数（自绘页的“提示框”）：显示约 1 秒后自己消失
        private int _probeChan = -1;
        private long _probeTs;
        private double _probeVal;
        private DateTime _probeHideAt = DateTime.MinValue;
        private readonly DispatcherTimer _probeTimer;

        // ---- 页面自己的状态都在页面 VM（DataContext）里，页面实例由 Nav 缓存 ----
        private readonly TrendPageModel _state;
        

        // 三条系列色走主题令牌（Canvas 是代码手绘，拿不到 DynamicResource，按 key 取）；
        // 网格 / 轴线这种图表叠加色主题库暂无对应令牌，仍留原值。
        private Brush PressureBrush => Hmi.Themes.ThemeBrushes.Get("Blue.Series.Brush");
        private Brush TempBrush => Hmi.Themes.ThemeBrushes.Get("Red.Series.Brush");
        private Brush FlowBrush => Hmi.Themes.ThemeBrushes.Get("Green.Series.Brush");
        private Brush GridBrush => Hmi.Themes.ThemeBrushes.Get("ChartGrid.Line.Brush");
        private Brush AxisBrush => Hmi.Themes.ThemeBrushes.Get("ChartAxis.Text.Brush");

        public PageTrend()
        {
            // XAML 里给默认单选按钮置 IsChecked 会触发 Checked 事件，
            // 那时后面的控件还没建出来（RbLive 为 null），SaveState 会把 _state.Live 写成 false。
            // 所以先压住事件，等控件全部建好、RestoreState 再按静态状态恢复。
            _suppress = true;
            InitializeComponent();
            // 页面自己的 VM：运行时数据经 Shell 取；页面由 Nav 缓存，状态不跨页污染。
            _state = new TrendPageModel(AppHost.Current.Live, AppHost.Current.Trend);
            DataContext = _state;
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
                CbAuto.IsChecked = _state.Auto;
                // 数据源固定实时：进页不恢复上次的历史选择，也不自动加载任何 CSV，
                // 历史文件只能由操作员点「选择历史文件…」当场挑。
                _histFile = "";
                _histError = "";
                RbLive.IsChecked = true;
                RbHist.IsChecked = false;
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
            switch (_state.Channel)
            {
                case 1: RbT.IsChecked = true; break;
                case 2: RbF.IsChecked = true; break;
                case 3: RbAll.IsChecked = true; break;
                default: RbP.IsChecked = true; break;
            }
            // 数据源恒为实时：历史模式/历史文件都不记忆。
            RbLive.IsChecked = true;
            RbHist.IsChecked = false;
            CbAuto.IsChecked = _state.Auto;
            _suppress = false;

            // "是不是用户亲手选的"由 _state.UserPick 本身保存（页面实例复用，不必再拷一份）。
            MiniPanel.Visibility = _state.Mini ? Visibility.Visible : Visibility.Collapsed;
            ApplyMiniHeight();
        }

        /// <summary>按 _state.MiniHeight 设三块小曲线的高度（拖拽手柄改的就是这个值）。</summary>
        private void ApplyMiniHeight()
        {
            if (MiniP is null) return;
            MiniP.Height = _state.MiniHeight;
            MiniF.Height = _state.MiniHeight;
            MiniT.Height = _state.MiniHeight;
        }

        private void ThumbMiniResize_DragDelta(object sender, DragDeltaEventArgs e)
        {
            _state.MiniHeight = Math.Clamp(_state.MiniHeight + e.VerticalChange, 60.0, 340.0);
            ApplyMiniHeight();
            Redraw();
        }

        private void SaveState()
        {
            // 构造期控件还没建全时不记账，免得把默认值（假）写进静态状态。
            if (RbLive is null || RbHist is null) return;
            _state.Channel = RbAll?.IsChecked == true ? 3
                   : RbT?.IsChecked == true ? 1
                   : RbF?.IsChecked == true ? 2 : 0;
            _state.Auto = CbAuto?.IsChecked == true;
            _state.Mini = MiniPanel?.Visibility == Visibility.Visible;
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
            // 取一次快照即可：它是个复用视图（零分配），后面的判重与重绘都用这一份。
            IReadOnlyList<TrendPointModel> points = IsLive ? _state.Trend.GetTrendSnapshot() : Array.Empty<TrendPointModel>();
            var lastTs = points.Count == 0 ? long.MinValue : points[^1].Ts;
            bool plc = _state.Live.PlcOk == true;
            bool modbus = AppHost.Current.Status.ModbusOk == true;
            int window = AppHost.Current.Cond.TimeWindowSec;
            string source = _state.Trend.TrendSource ?? "";
            if (lastTs == _lastPaintTs && points.Count == _lastPaintCount &&
                plc == _lastPaintPlc && modbus == _lastPaintModbus &&
                window == _lastPaintWindow && source == _lastPaintSource)
                return;

            _lastPaintTs = lastTs;
            _lastPaintCount = points.Count;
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
            BtnChooseHistory.IsEnabled = false;
            try
            {
                if (string.IsNullOrWhiteSpace(filePath)) filePath = AppHost.Current.Curves.Newest();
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

                // 历史曲线归 WPF：本程序的 curve_*.csv 与采集会话文件都由 TrendCsvService 解析
                // （旧工程的 RYdata / 17 列台架文件已不再兼容，用户口径：不留兼容分支）。
                var loaded = new List<TrendPointModel>();
                var sourceLabel = "";
                var loadErr = "";
                await Task.Run(() =>
                {
                    if (AppHost.Current.Curves.TryLoadAny(filePath, out var pts, out var src, out var err))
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

        // 工程量程：压力、流量的上下限直接取自 modbus.json 里 analog 模块的两个通道
        // （devices[key=analog].channels[name=pressure|flow] 的 eng_low/eng_high）——
        // 引擎与界面共用这一份配置。进入页面即重读，改完切回曲线就生效，不用重启；
        // 只有勾了「Y 轴自适应」时这些配置不参与绘制。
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
                string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Modbus", "config", "modbus.json");
                if (!System.IO.File.Exists(path)) return;
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("modbus_tcp", out var mb) ||
                    mb.ValueKind != JsonValueKind.Object) return;
                if (!mb.TryGetProperty("devices", out var devs) || devs.ValueKind != JsonValueKind.Array) return;

                foreach (var d in devs.EnumerateArray())
                {
                    if (d.ValueKind != JsonValueKind.Object) continue;
                    if (!d.TryGetProperty("key", out var k) || k.ValueKind != JsonValueKind.String) continue;
                    if (k.GetString() != "analog") continue;
                    if (!d.TryGetProperty("channels", out var chs) || chs.ValueKind != JsonValueKind.Array) break;

                    foreach (var c in chs.EnumerateArray())
                    {
                        if (c.ValueKind != JsonValueKind.Object) continue;
                        if (!c.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) continue;
                        string? ch = n.GetString();
                        if (ch == "pressure")
                        {
                            double lo = ReadNum(c, "eng_low", _pLo), hi = ReadNum(c, "eng_high", _pHi);
                            if (hi > lo) { _pLo = lo; _pHi = hi; }
                        }
                        else if (ch == "flow")
                        {
                            double lo = ReadNum(c, "eng_low", _fLo), hi = ReadNum(c, "eng_high", _fHi);
                            if (hi > lo) { _fLo = lo; _fHi = hi; }
                        }
                    }
                    break;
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
            _state.UserPick = true;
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
            // 对话框默认落在“文档”，操作员找不到曲线目录。默认指到本次曲线 CSV 所在目录（bin\Ui\data\RYCURVE）。
            var csv = AppHost.Current.Status.CsvPath;
            var curveDir = string.IsNullOrEmpty(csv) ? null : System.IO.Path.GetDirectoryName(csv);
            if (!string.IsNullOrEmpty(curveDir) && System.IO.Directory.Exists(curveDir))
                dialog.InitialDirectory = curveDir;

            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

            await SelectHistoryFileAsync(dialog.FileName);
        }

        internal async Task SelectHistoryFileAsync(string filePath)
        {
            _suppress = true;
            RbHist.IsChecked = true;
            _suppress = false;
            _state.UserPick = true;
            SaveState();
            await LoadHistoryAsync(filePath);
            Redraw();
        }

        private void BtnMini_Click(object sender, RoutedEventArgs e)
        {
            _state.Mini = !_state.Mini;
            MiniPanel.Visibility = _state.Mini ? Visibility.Visible : Visibility.Collapsed;
            if (_state.Mini) { ApplyMiniHeight(); Redraw(); }
        }

        // ---------------------------------------------------------------- paint
        /// <summary>画布的实际尺寸（--bench 记录环境用）。</summary>
        internal double ChartWidth => ChartCanvas?.ActualWidth ?? 0;
        internal double ChartHeight => ChartCanvas?.ActualHeight ?? 0;

        /// <summary>
        /// --bench 用：连续重绘 iterations 次，返回单次平均耗时（ms）与单次分配字节。
        /// 先跑一帧预热，把布局、字体缓存、Geometry 首次构造这些一次性开销排除掉。
        /// </summary>
        internal (double Ms, long Bytes) BenchRedraw(int iterations)
        {
            Redraw();
            var alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++) Redraw();
            sw.Stop();
            var alloc1 = GC.GetAllocatedBytesForCurrentThread();
            return (sw.Elapsed.TotalMilliseconds / iterations, iterations > 0 ? (alloc1 - alloc0) / iterations : 0);
        }

        private void Redraw()
        {
            if (ChartCanvas is null) return;
            bool plcUp = _state.Live.PlcOk;
            bool mbUp = AppHost.Current.Status.ModbusOk;
            bool linked = plcUp || mbUp;

            double w = ChartCanvas.ActualWidth;
            double h = ChartCanvas.ActualHeight;

            // 快照只取一次（复用视图，零分配）：绘制、是否有信号、点击读数都用这一份。
            IReadOnlyList<TrendPointModel> series = IsLive ? _state.Trend.GetTrendSnapshot() : _hist;

            bool hasSignal = HasSignal(series);

            // 有真实数据且链路在线，才自动从"历史文件"切到"实时采集"（操作员手动选过就不动他）。
            if (!_state.UserPick && !IsLive && hasSignal && linked)
            {
                _suppress = true;
                RbLive.IsChecked = true;
                _suppress = false;
                SaveState();
            }

            _lastSeries = series;   // 点击读数要用到当前这批点

            if (w >= 80 && h >= 60)
            {
                if (series.Count < 2)
                {
                    TrendPainter.BeginFrame(ChartCanvas);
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
                    TrendPainter.BeginFrame(ChartCanvas);
                    if (RbAll?.IsChecked == true) DrawStacked(series, w, h);
                    else DrawSingle(series, w, h);
                }
            }

            DrawMinis(series);
            UpdateTexts(series, linked, mbUp);
        }

        private static bool HasSignal(IReadOnlyList<TrendPointModel> snap)
        {
            int from = Math.Max(0, snap.Count - 6);
            for (int i = from; i < snap.Count; ++i)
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

        private void UpdateTexts(IReadOnlyList<TrendPointModel> series, bool linked, bool mbUp)
        {
            string src = _state.Trend.TrendSourceBrief ?? "";
            var en = Localization.Lang.IsEnglish;
            if (IsLive)
            {
                // 实时采集不在这里重复设备状态/仿真提示：底部那一行（Foot）已经写明点数、窗口
                // 与数据源摘要，再放一份只会占地方。这一格只留空白，历史模式下才写字。
                SrcInfo.Text = "";

                int win = AppHost.Current.Cond.TimeWindowSec;
                // 底部只留一行：点数 + 窗口 + 数据源摘要（设备明细/raw/逐通道工程量不再往这里堆）。
                Foot.Text = string.Format(CultureInfo.InvariantCulture,
                    "live  {0} pts  window {1} s  |  {2}",
                    series.Count, win,
                    string.IsNullOrEmpty(src) ? (en ? "source unknown" : "数据源未知") : src);
                Foot.Text += _vp.ZoomMode
                    ? (en ? "   [zoomed " + (_vp.CurSpanMs / 1000.0).ToString("0.#") + " s, right-click to reset]"
                          : "   [已缩放 " + (_vp.CurSpanMs / 1000.0).ToString("0.#") + " s，右键复位]")
                    : (en ? "   wheel = zoom, drag = pan" : "   滚轮缩放 / 左键拖动平移");
                Foot.ToolTip = null;
            }
            else
            {
                SrcInfo.Text = "　|　" + (!string.IsNullOrEmpty(_histError)
                    ? _histError
                    : string.IsNullOrEmpty(src)
                        ? (en ? "Choose a history CSV file" : "请选择历史 CSV 文件")
                        : (en ? "History source: " : "历史来源：") + src);
                // 没选文件的时候整段来源/文件都不显示，只留点数，不要出现空着的“来源=”。
                var srcPart = string.IsNullOrEmpty(_histSource) ? ""
                    : (en ? "   source=" + _histSource : "   来源=" + _histSource);
                var filePart = string.IsNullOrEmpty(_histFile) ? ""
                    : (en ? "   curve file: " + _histFile : "   当前曲线文件：" + _histFile);
                Foot.Text = (en ? series.Count + "  points" : series.Count + " 点") + srcPart + filePart;
                Foot.ToolTip = string.IsNullOrEmpty(_histFile) ? null : _histFile;
                if (!linked && mbUp)
                {
                    Foot.Text += en
                        ? "   (Ethernet modules are online - switch to Live for current values)"
                        : "   （以太网模块已连上，切到「实时采集」看当前值）";
                }
            }
        }

        // ---- 取某一通道在数据里的实际范围（自适应用）----
        private static bool DataRange(IReadOnlyList<TrendPointModel> series, Func<TrendPointModel, double> sel,
                                      out double mn, out double mx)
            => TrendPainter.DataRange(series, sel, out mn, out mx);

        private void RangeFor(int chan, IReadOnlyList<TrendPointModel> series, out double mn, out double mx)
        {
            Func<TrendPointModel, double> sel = chan == 1 ? p => p.Temperature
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

        private void SeriesWindow(IReadOnlyList<TrendPointModel> series, out long startTs, out long spanMs, bool ignoreZoom = false)
            => _vp.SeriesWindow(series, IsLive, AppHost.Current.Cond.TimeWindowSec, out startTs, out spanMs, ignoreZoom);

        /// <summary>画网格 + 左侧刻度 + 底部时间刻度。</summary>
        private void DrawFrame(Canvas c, double left, double top, double plotW, double plotH,
                               double mn, double mx, string fmt, long spanMs, bool yLabels, long startTs)
            => TrendPainter.DrawFrame(c, GridBrush, AxisBrush, left, top, plotW, plotH,
                                      mn, mx, fmt, spanMs, yLabels, startTs);

        /// <summary>不带起点时间的重载：只用于自检等场景，等价于起点为 1970 基准。</summary>
        internal static string TimeTickLabel(long spanMs, int index) => TrendPainter.TimeTickLabel(spanMs, index);

        /// <summary>时间轴刻度（实现在 TrendPainter，自检仍从这里调）。</summary>
        internal static string TimeTickLabel(long spanMs, int index, long startTs)
            => TrendPainter.TimeTickLabel(spanMs, index, startTs);

        private void PlotLine(Canvas c, IReadOnlyList<TrendPointModel> series, Func<TrendPointModel, double> sel, Brush brush,
                              double left, double top, double plotW, double plotH,
                              double mn, double mx, long startTs, long spanMs)
            => TrendPainter.PlotLine(c, series, sel, brush, left, top, plotW, plotH, mn, mx, startTs, spanMs);

        // ===================== 自绘页缩放 / 平移 =====================
        private const double PlotLeft = TrendPainter.PlotLeft, PlotRight = TrendPainter.PlotRight;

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

        /// <summary>未缩放时的默认窗口宽度（毫秒）：取 120 秒与数据全长里较小的那个。</summary>
        private long DefaultSpanMs() => _vp.DefaultSpanMs(AppHost.Current.Cond.TimeWindowSec);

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

        private void ClampView(ref long start, ref long span) => _vp.ClampView(ref start, ref span);

        /// <summary>滚轮缩放时间轴：以鼠标位置为中心放大/缩小；第一次滚轮以「当前窗口」或默认 120 秒为基准。</summary>
        private void ChartCanvas_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            if (_vp.DataLastTs <= _vp.DataFirstTs) return;
            var (newStart, newSpan) = _vp.ZoomStep(ChartFrac(e.GetPosition(ChartCanvas).X), e.Delta,
                                                   AppHost.Current.Cond.TimeWindowSec);
            _vp.ZoomMode = true;
            _vp.ViewSpanMs = newSpan;
            _vp.ViewLagMs = Math.Max(0, _vp.DataLastTs - (newStart + newSpan));
            _vp.ViewStartTs = newStart;
            Redraw();
            e.Handled = true;
        }

        private void ChartCanvas_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_vp.DataLastTs <= _vp.DataFirstTs) return;
            _dragging = true;
            _vp.IsDragActive = true;
            _clickMoved = false;
            _dragLast = e.GetPosition(ChartCanvas);
            _dragDownX = _dragLast.X;
            _vp.DragStartTs = _vp.CurSpanMs > 0 ? _vp.CurStartTs : _vp.DataFirstTs;
            _vp.DragStartSpanMs = _vp.CurSpanMs > 0 ? _vp.CurSpanMs : DefaultSpanMs();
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
            var (start, span) = _vp.DragStep(dx, plotW);
            _vp.ZoomMode = true;
            _vp.ViewStartTs = start;
            _vp.ViewSpanMs = span;
            Redraw();
        }

        private void ChartCanvas_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            _vp.IsDragActive = false;
            ChartCanvas.ReleaseMouseCapture();

            if (_clickMoved)
            {
                // 拖完记住「落后最新多少秒」，窗口保持这个落差继续往前滑（不会跳回原位）
                _vp.ViewLagMs = Math.Max(0, _vp.DataLastTs - (_vp.ViewStartTs + _vp.ViewSpanMs));
                _vp.ZoomMode = true;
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
            if (_vp.DataLastTs <= _vp.DataFirstTs || _vp.CurSpanMs <= 0) return;
            var series = _lastSeries;
            if (series is null || series.Count < 2) return;

            double plotW = ChartPlotWidth();
            if (plotW < 40) return;

            const double top1 = 16, bottom1 = 28, leftS = 64, topS = 8, bottomS = 26, gap = 8;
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

            Func<TrendPointModel, double> sel = chan == 1 ? s => s.Temperature
                : chan == 2 ? s => s.Flow : s => s.Pressure;

            long start = _vp.CurStartTs, span = _vp.CurSpanMs;
            double frac = (p.X - leftS) / plotW;
            long targetTs = start + (long)(span * frac);
            TrendPointModel? best = null;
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
            _vp.Reset();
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
                Hmi.Themes.ThemeBrushes.GetColor("ChartAxis.Text.Brush") ?? Colors.Transparent) { Opacity = 0.45 };
            c.Children.Add(new Line { X1 = x, X2 = x, Y1 = top, Y2 = top + plotH, Stroke = guide, StrokeThickness = 1 });
            if (y >= top && y <= top + plotH)
                c.Children.Add(new Line { X1 = left, X2 = left + plotW, Y1 = y, Y2 = y, Stroke = guide, StrokeThickness = 1 });

            var clock = DateTimeOffset.FromUnixTimeMilliseconds(_probeTs).ToLocalTime();
            double rel = (_probeTs - startTs) / 1000.0;
            string head = _probeVal.ToString(fmt, CultureInfo.InvariantCulture) + " " + unit;
            string tail = clock.ToString("HH:mm:ss") + "  (+" + rel.ToString("0.0", CultureInfo.InvariantCulture) + " s)";

            var box = new Border
            {
                Background = Hmi.Themes.ThemeBrushes.Get("Ui.Surface.Card"),
                BorderBrush = Hmi.Themes.ThemeBrushes.Get("Ui.Line.Border"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 4, 6, 4),
                Child = new TextBlock
                {
                    Text = head + "\n" + tail,
                    FontSize = 11,
                    Foreground = Hmi.Themes.ThemeBrushes.Get("Ui.Text.Primary")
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

        private void DrawSingle(IReadOnlyList<TrendPointModel> series, double w, double h)
        {
            const double left = 64, right = 14, top = 16, bottom = 28;
            double plotW = w - left - right;
            double plotH = h - top - bottom;
            if (plotW < 20 || plotH < 20) return;

            int chan = RbT?.IsChecked == true ? 1 : RbF?.IsChecked == true ? 2 : 0;
            string unit = chan == 1 ? "℃" : chan == 2 ? "L/min" : "bar";
            Func<TrendPointModel, double> sel = chan == 1 ? p => p.Temperature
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
        private void DrawStacked(IReadOnlyList<TrendPointModel> series, double w, double h)
        {
            // gap 必须容下「上一条带底部的 X 轴时刻文字（带底下 4~19 px）」与
            // 「下一条带顶端的第一个 Y 刻度（带顶上方 8 px）」两段，否则三格会互相压字：
            // 需要 gap > 19 + 8，取 30 留余量。
            const double left = 64, right = 14, top = 8, bottom = 26, gap = 30;
            double plotW = w - left - right;
            double plotH = h - top - bottom;
            double bandH = (plotH - gap * 2) / 3.0;
            if (plotW < 20 || bandH < 24) return;

            SeriesWindow(series, out long startTs, out long spanMs);

            var bands = new (int chan, string name, Func<TrendPointModel, double> sel, Brush brush, string unit)[]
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
                    // 通道名是代码拼的（压力 / 流量 / 温度 + 单位），必须过词条表；
                    // 词条键就是拼好的整串（Lang.cs 里 "压力 (bar)" / "流量 (L/min)" / "温度 (℃)"）。
                    Text = Localization.Lang.Translate(bands[i].name + " (" + bands[i].unit + ")"),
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
        private void DrawMinis(IReadOnlyList<TrendPointModel> series)
        {
            if (MiniPanel is null || MiniPanel.Visibility != Visibility.Visible) return;

            // 刚由 Collapsed 切成 Visible（或页面一进来 Mini 就是展开状态）时，这一拍布局还没跑，
            // 三块小曲线的 ActualWidth/ActualHeight 仍是 0，TrendPainter.DrawMini 会当场 return——
            // 表现就是“第一次打开小看板空白，关掉再开才有”。这里先强制同步布局一次再画。
            if ((MiniP is not null && (MiniP.ActualWidth < 20 || MiniP.ActualHeight < 20)) ||
                (MiniF is not null && (MiniF.ActualWidth < 20 || MiniF.ActualHeight < 20)) ||
                (MiniT is not null && (MiniT.ActualWidth < 20 || MiniT.ActualHeight < 20)))
            {
                MiniPanel.UpdateLayout();
            }

            DrawMini(MiniP, series, p => p.Pressure, PressureBrush, 0);
            DrawMini(MiniF, series, p => p.Flow, FlowBrush, 2);
            DrawMini(MiniT, series, p => p.Temperature, TempBrush, 1);
        }

        private void DrawMini(Canvas? c, IReadOnlyList<TrendPointModel> series, Func<TrendPointModel, double> sel, Brush brush, int chan)
        {
            if (c is null) return;
            SeriesWindow(series, out long startTs, out long spanMs, true);   // 小看板固定 120 秒窗口，不看主图缩放
            TrendPainter.DrawMini(c, series, sel, brush, GridBrush, AxisBrush, chan, startTs, spanMs);
        }
    }

    /// <summary>采集参数页保存后广播一次：曲线页重读量程并立即重画（不切页、不重启）。</summary>
    internal static class AxisSync
    {
        public static event Action? Changed;
        public static void Raise() => Changed?.Invoke();
    }
}



