using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using WpfAppUI.Interop;
using WpfAppUI.Localization;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// Pressure / temperature / flow trend.
    ///
    /// Two data sources:
    ///   live  - the 500 ms acquisition ring buffer inside the view model;
    ///   hist  - the DLL export Core_GetTrend, which reads the migrated legacy
    ///           RYdata CSVs and, when those recordings carry no signal, returns a
    ///           generated 6 minute curve (source = "sim").
    /// One channel is drawn at a time (or all three normalised); the channel
    /// switches are ordinary radio buttons, so a click always changes the plot.
    /// </summary>
    public partial class PageTrend : Page
    {
        private readonly DispatcherTimer _repaint;
        private readonly List<TrendPoint> _hist = new();
        private string _histSource = "";
        private string _histFile = "";
        private bool _loadedHist;
        private bool _userPick;        // the operator clicked a data-source radio
        private bool _suppress;        // a source radio is being set by code
        private bool _autoLive;        // switched to live because hardware came online

        private static readonly Brush PressureBrush = new SolidColorBrush(Color.FromRgb(0x42, 0x85, 0xF4));
        private static readonly Brush TempBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0x5C, 0x5C));
        private static readonly Brush FlowBrush = new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59));
        private static readonly Brush GridBrush = new SolidColorBrush(Color.FromArgb(0x60, 0x80, 0x80, 0x80));

        public PageTrend()
        {
            InitializeComponent();
            _repaint = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _repaint.Tick += (_, _) => Redraw();
            Loaded += (_, _) =>
            {
                _repaint.Start();
                SizeChanged += OnSizeChanged;
                if (!_loadedHist) LoadHistory();
                Redraw();
            };
            Unloaded += (_, _) => { _repaint.Stop(); SizeChanged -= OnSizeChanged; };
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

        // ---------------------------------------------------------------- data
        private bool IsLive => RbLive?.IsChecked == true;

        private void LoadHistory()
        {
            _loadedHist = true;
            _hist.Clear();
            var data = CoreApi.Trend("history");
            if (data is null)
            {
                SrcInfo.Text = Lang.Map("DLL 未启动，无法读取历史/模拟曲线");
                return;
            }

            _histSource = data.Value.TryGetProperty("source", out var s) ? s.GetString() ?? "" : "";
            _histFile = data.Value.TryGetProperty("file", out var f) ? f.GetString() ?? "" : "";

            if (data.Value.TryGetProperty("points", out var pts) && pts.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pts.EnumerateArray())
                {
                    long ts = (long)(p.GetProperty("t").GetDouble() * 1000.0);
                    _hist.Add(new TrendPoint
                    {
                        Ts = ts,
                        Pressure = p.GetProperty("p").GetDouble(),
                        Temperature = p.GetProperty("ti").GetDouble(),
                        Flow = p.GetProperty("f").GetDouble()
                    });
                }
            }

            SrcInfo.Text = _histSource switch
            {
                "sim" => Lang.Map("历史记录无可用的压力/温度/流量，已改用 DLL 生成的模拟曲线"),
                "session" => Lang.Map("本机试验记录：") + System.IO.Path.GetFileName(_histFile),
                _ => Lang.Map("历史记录：") + System.IO.Path.GetFileName(_histFile)
            };
            Foot.Text = string.Format(CultureInfo.InvariantCulture, "{0} points, {1}",
                                      _hist.Count,
                                      _histSource == "sim" ? "simulated"
                                      : _histSource == "session" ? "session CSV" : "legacy CSV");
        }

        private void ChanChanged(object sender, RoutedEventArgs e) => Redraw();

        // 工程量程：和设备配置一致（service.json 的 pressure/flow eng_low/eng_high、
        // AR0893 的 PT 系列 -50~300℃）。改量程时这里跟着改，Y 轴不会骗人。
        private const double PFullLo = 0.0, PFullHi = 400.0;     // bar（现场变送器 0~40 MPa）
        private const double TFullLo = -50.0, TFullHi = 300.0;   // ℃
        private const double FFullLo = 0.0, FFullHi = 20.0;      // L/min（暂按管路标牌，待流量计铭牌）

        private void AxisChanged(object sender, RoutedEventArgs e)
        {
            if (IsLoaded) Redraw();
        }

        private void SourceChanged(object sender, RoutedEventArgs e)
        {
            // XAML sets the default radio before the page is loaded; that is not a pick.
            if (_suppress || !IsLoaded) return;
            _userPick = true;
            if (!IsLive && !_loadedHist) LoadHistory();
            Redraw();
        }

        private void BtnReload_Click(object sender, RoutedEventArgs e)
        {
            if (IsLive) { Redraw(); return; }
            LoadHistory();
            Redraw();
        }

        // ---------------------------------------------------------------- paint
        private void Redraw()
        {
            if (ChartCanvas is null) return;
            var vm = DataContext as MainViewModel;
            bool plcUp = vm != null && vm.PlcOk;
            bool mbUp = vm != null && vm.ModbusOk;
            bool linked = plcUp || mbUp;

            // A live curve is only legitimate when an acquisition path is up AND a
            // non-zero sample has arrived. Otherwise the canned history/sim curve
            // stays on screen and the hint states why.
            bool hasSignal = false;
            if (vm != null)
            {
                var snap = vm.GetTrendSnapshot();
                int from = Math.Max(0, snap.Length - 6);
                for (int i = from; i < snap.Length; ++i)
                {
                    var pt = snap[i];
                    // NaN = 模块那一拍没数/通道无效（断线），不算"有信号"。
                    double sum = 0;
                    if (double.IsFinite(pt.Pressure)) sum += Math.Abs(pt.Pressure);
                    if (double.IsFinite(pt.Temperature)) sum += Math.Abs(pt.Temperature);
                    if (double.IsFinite(pt.Flow)) sum += Math.Abs(pt.Flow);
                    if (sum > 1e-6)
                    {
                        hasSignal = true;
                        break;
                    }
                }
            }

            if (vm != null && !_userPick && !IsLive)
            {
                // 有信号还不够：链路必须真在线才允许自动切"实时采集"，否则拔网线后
                // 残留的旧值会把页面顶到实时曲线，看上去像"还连着真机"。
                if (hasSignal && linked)
                {
                    _suppress = true;
                    RbLive.IsChecked = true;
                    _suppress = false;
                    _autoLive = true;
                }
                else
                {
                    SrcInfo.Text = Lang.Map(!linked
                        ? "未连接下位机，当前显示历史 / 模拟曲线"
                        : mbUp
                            ? "已连接以太网模块，尚未收到有效数据，当前显示历史 / 模拟曲线"
                            : "PLC 通讯正常、以太网模块无应答，当前显示历史 / 模拟曲线");
                }
            }

            double w = ChartCanvas.ActualWidth;
            double h = ChartCanvas.ActualHeight;
            if (w < 80 || h < 60) return;

            List<TrendPoint> series = IsLive && vm != null ? new List<TrendPoint>(vm.GetTrendSnapshot()) : _hist;
            if (series.Count < 2)
            {
                ChartCanvas.Children.Clear();
                EmptyHint.Visibility = Visibility.Visible;
                EmptyHint.Text = Lang.Map(IsLive
                    ? "实时采集暂无数据。开始试验或等待 500 ms 采样后自动出现。"
                    : "未读取到曲线数据。点“重新读取”从 DLL 取历史/模拟曲线。");
                return;
            }
            EmptyHint.Visibility = Visibility.Collapsed;
            ChartCanvas.Children.Clear();

            const double left = 64, right = 14, top = 12, bottom = 28;
            double plotW = w - left - right;
            double plotH = h - top - bottom;

            bool all = RbAll?.IsChecked == true;

            // Which channel and unit
            int chan = RbT?.IsChecked == true ? 1 : RbF?.IsChecked == true ? 2 : 0;
            string unit = chan == 1 ? "℃" : chan == 2 ? "L/min" : "bar";
            // Per channel extent, used both for the single-channel axis and for the
            // normalised "all" overlay.
            double pmin = double.MaxValue, pmax = double.MinValue;
            double tmin = double.MaxValue, tmax = double.MinValue;
            double fmin = double.MaxValue, fmax = double.MinValue;
            foreach (var p in series)
            {
                if (double.IsFinite(p.Pressure))
                {
                    if (p.Pressure < pmin) pmin = p.Pressure;
                    if (p.Pressure > pmax) pmax = p.Pressure;
                }
                if (double.IsFinite(p.Temperature))
                {
                    if (p.Temperature < tmin) tmin = p.Temperature;
                    if (p.Temperature > tmax) tmax = p.Temperature;
                }
                if (double.IsFinite(p.Flow))
                {
                    if (p.Flow < fmin) fmin = p.Flow;
                    if (p.Flow > fmax) fmax = p.Flow;
                }
            }
            // 整条通道都是 NaN（比如温度模块 8 路全断线）：给一个 0..1 的空坐标，
            // 后面画不出点就只剩网格，顶部显示 "--"，不要用一个假值撑起坐标轴。
            if (pmin > pmax) { pmin = 0; pmax = 0; }
            if (tmin > tmax) { tmin = 0; tmax = 0; }
            if (fmin > fmax) { fmin = 0; fmax = 0; }
            static void Pad(ref double lo, ref double hi)
            {
                if (Math.Abs(hi - lo) < 1e-6) { hi = lo + 1; }
                double pad = (hi - lo) * 0.08;
                lo -= pad; hi += pad;
            }
            // Y 轴默认钉在工程量程上：设备没跑起来时压力只在 0.00x bar 抖，按数据
            // 自适应会把这点噪声放大成满屏锯齿（看上去像在跑）。勾"Y 轴自适应"才伸缩。
            if (CbAuto?.IsChecked == true)
            {
                Pad(ref pmin, ref pmax);
                Pad(ref tmin, ref tmax);
                Pad(ref fmin, ref fmax);
            }
            else
            {
                pmin = PFullLo; pmax = PFullHi;
                tmin = TFullLo; tmax = TFullHi;
                fmin = FFullLo; fmax = FFullHi;
            }

            double min, max;
            Func<TrendPoint, double> pick;

            if (all)
            {
                min = 0; max = 1;
                Func<TrendPoint, double> norm = RbT?.IsChecked == true ? p => p.Temperature
                    : RbF?.IsChecked == true ? p => p.Flow : p => p.Pressure;
                pick = norm;   // unused in the all branch below
            }
            else
            {
                pick = chan == 1 ? p => p.Temperature : chan == 2 ? p => p.Flow : p => p.Pressure;
                min = chan == 1 ? tmin : chan == 2 ? fmin : pmin;
                max = chan == 1 ? tmax : chan == 2 ? fmax : pmax;
            }

            // Grid + Y labels
            for (int i = 0; i <= 4; i++)
            {
                double y = top + plotH * i / 4.0;
                ChartCanvas.Children.Add(new Line
                {
                    X1 = left, X2 = left + plotW, Y1 = y, Y2 = y,
                    Stroke = GridBrush, StrokeThickness = 1
                });
                double v = max - (max - min) * i / 4.0;
                var label = new TextBlock
                {
                    Text = all ? (100 - i * 25) + "%" : FormatTick(v, chan),
                    FontSize = 11,
                    Foreground = GridBrush,
                    Width = 58,
                    TextAlignment = TextAlignment.Right
                };
                Canvas.SetLeft(label, 0);
                Canvas.SetTop(label, y - 8);
                ChartCanvas.Children.Add(label);
            }

            long firstTs = series[0].Ts;
            long lastTs = series[series.Count - 1].Ts;
            long spanMs = Math.Max(1, lastTs - firstTs);
            if (IsLive && vm != null) spanMs = Math.Max(10, vm.TimeWindowSec) * 1000L;

            // X labels: elapsed seconds
            for (int i = 0; i <= 4; i++)
            {
                double x = left + plotW * i / 4.0;
                long sec = spanMs / 1000 * i / 4;
                var t = new TextBlock
                {
                    Text = sec.ToString() + "s",
                    FontSize = 11,
                    Foreground = GridBrush,
                    Width = 44,
                    TextAlignment = TextAlignment.Center
                };
                Canvas.SetLeft(t, x - 22);
                Canvas.SetTop(t, top + plotH + 4);
                ChartCanvas.Children.Add(t);
            }

            void Draw(Func<TrendPoint, double> sel, Brush brush, string? name)
            {
                long startTs = IsLive ? lastTs - spanMs : firstTs;
                double span = (max - min) == 0 ? 1.0 : (max - min);
                var segs = new List<List<Point>>();
                var cur = new List<Point>();
                foreach (var p in series)
                {
                    if (p.Ts < startTs) continue;
                    double v = sel(p);
                    if (!double.IsFinite(v))
                    {
                        // 这一拍模块没数/通道无效：断开折线，不要把前后两点连起来假装连续。
                        if (cur.Count >= 2) segs.Add(cur);
                        cur = new List<Point>();
                        continue;
                    }
                    double nx = (p.Ts - startTs) / (double)spanMs;
                    double ny = Math.Clamp((v - min) / span, -0.05, 1.05);
                    cur.Add(new Point(left + nx * plotW, top + plotH * (1 - ny)));
                }
                if (cur.Count >= 2) segs.Add(cur);
                foreach (var pts in segs)
                {
                    var poly = new Polyline { Stroke = brush, StrokeThickness = 1.8, SnapsToDevicePixels = true };
                    poly.Points = new PointCollection(pts);   // one object, not a point per Add
                    ChartCanvas.Children.Add(poly);
                }
                if (segs.Count == 0) return;

                if (name != null)
                {
                    var legend = new TextBlock
                    {
                        Text = name, FontSize = 12, Foreground = brush, FontWeight = FontWeights.SemiBold
                    };
                    Canvas.SetLeft(legend, left + 8);
                    Canvas.SetTop(legend, top + 4 + (name == "压力" ? 0 : name == "温度" ? 20 : 40));
                    ChartCanvas.Children.Add(legend);
                }
            }

            if (all)
            {
                Draw(p => (p.Pressure - pmin) / (pmax - pmin), PressureBrush, Lang.Map("压力"));
                Draw(p => (p.Temperature - tmin) / (tmax - tmin), TempBrush, Lang.Map("温度"));
                Draw(p => (p.Flow - fmin) / (fmax - fmin), FlowBrush, Lang.Map("流量"));
            }
            else
            {
                Draw(pick, chan == 1 ? TempBrush : chan == 2 ? FlowBrush : PressureBrush, null);
                var axis = new TextBlock
                {
                    Text = unit, FontSize = 12, Foreground = GridBrush
                };
                Canvas.SetLeft(axis, 4);
                Canvas.SetTop(axis, top - 2);
                ChartCanvas.Children.Add(axis);
            }

            if (!IsLive)
            {
                Foot.Text = string.Format(CultureInfo.InvariantCulture,
                    "{0}  points   source={1}   {2}",
                    series.Count, _histSource, System.IO.Path.GetFileName(_histFile));
            }
            else
            {
                int win = vm?.TimeWindowSec ?? 120;
                if (vm?.MockModbus == true)
                {
                    SrcInfo.Text = Lang.Map("实时采集：内置 MOCK 从站数据（正弦波，非真机读数）");
                }
                else
                {
                    SrcInfo.Text = _autoLive && !_userPick
                        ? Lang.Map("已检测到下位机数据，自动显示实时曲线（500 ms 采样）")
                        : string.Format(CultureInfo.InvariantCulture,
                            "{0} {1} {2}", Lang.Map("实时采集"), series.Count, Lang.Map("点，采样间隔 500 ms"));
                }
                Foot.Text = string.Format(CultureInfo.InvariantCulture,
                    "live  {0} pts  window {1} s  simulate={2}  mock={3}", series.Count, win,
                    vm?.Simulate == true ? "true" : "false",
                    vm?.MockModbus == true ? "true" : "false");
            }
        }

        private static string FormatTick(double v, int chan)
        {
            if (chan == 1) return v.ToString("0", CultureInfo.InvariantCulture);
            if (chan == 2) return v.ToString("0.0", CultureInfo.InvariantCulture);
            return v.ToString("0.##", CultureInfo.InvariantCulture);
        }
    }
}
