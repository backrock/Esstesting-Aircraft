using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WpfAppUI.Localization;
using WpfAppUI.Control;

using WpfAppUI.Model;
namespace WpfAppUI.Pages
{
    /// <summary>
    /// 通讯诊断页，版式对齐原型 diag：
    /// 三张链路卡（PLC / 油站 Modbus / RS485 预留）+ 当前应答帧 + PLC 配置 + 运行日志表。
    /// 本页只读，不发任何指令、不写任何寄存器；语言与主题入口已从本页移走（统一放设置页）。
    /// </summary>
    public partial class PageStatus : Page
    {
        private readonly StatusPageModel _state;

        // 日志行区自己维护：只追加新行，行数超上限从头部丢，避免每秒重建上百个控件。
        private const int MaxRows = 200;
        private readonly List<(string Time, string Src, string Level, string Msg)> _logLines = new();
        private readonly List<bool> _logWarn = new();
        private IDisposable? _tick;
        private int _shownCount;
        private string _lastLogText = "";

        // 日志行：HH:mm:ss 后面可能带 [UI] / [C++] 这类来源标签，其余都算正文。
        private static readonly Regex LineRe =
            new Regex(@"^(\d{2}:\d{2}:\d{2})\s*(?:\[([^\]]+)\])?\s*(.*)$", RegexOptions.Compiled);

        public PageStatus()
        {
            InitializeComponent();
            _state = new StatusPageModel(AppHost.Current.Live, AppHost.Current.Status);
            DataContext = _state;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // 进页先把日志铺满一次，再按秒增量追加。
            RebuildLog();
            UpdateLeds();
            // 1 秒心跳走全局 TickService（原来这一页自己开一个 DispatcherTimer）。
            _tick ??= Services.TickService.Current.Subscribe(OnTick);
            Dispatcher.BeginInvoke(new Action(() => RootScroll.ScrollToTop()),
                                   DispatcherPriority.Background);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) { _tick?.Dispose(); _tick = null; }

        private void OnTick()
        {
            UpdateLeds();
            RebuildLog();
        }

        /// <summary>PLC 灯与标签：在线绿、启动中/仿真黄、无应答红；Modbus 那两张卡走绑定，这里只补 PLC。</summary>
        private void UpdateLeds()
        {
            var state = AppHost.Current.Status.DeviceState ?? "";
            // 灯色三态各对应一个令牌 + 一个兜底色，不再用字符串比大小写的方式分档。
            string text;
            string brushKey;
            Color fallback;
            var okBox = false;
            if (state.Contains("仿真", StringComparison.Ordinal))
            {
                text = "仿真模式";
                brushKey = "Ui.State.Warn";
                fallback = Color.FromRgb(0xD9, 0x8A, 0x0B);
            }
            else if (state.Contains("启动", StringComparison.Ordinal))
            {
                text = "启动中";
                brushKey = "Ui.State.Warn";
                fallback = Color.FromRgb(0xD9, 0x8A, 0x0B);
            }
            else if (state.Contains("在线", StringComparison.Ordinal))
            {
                text = "在线";
                brushKey = "Ui.State.Ok";
                fallback = Color.FromRgb(0x22, 0xA0, 0x6B);
                okBox = true;
            }
            else
            {
                text = "离线";
                brushKey = "Ui.State.Err";
                fallback = Color.FromRgb(0xD9, 0x3B, 0x3B);
            }

            // 标签文字按当前语言取：状态串本身是中文键，切英文时在这里翻。
            PlcTagText.Text = Localization.Lang.Translate(text);
            LedPlc.Fill = UiResControl.Brush(brushKey, fallback);
            PlcTagText.Foreground = LedPlc.Fill;
            PlcTagBox.Background = UiResControl.Brush(okBox ? "Ui.State.Ok.Soft" : "Ui.Surface.Panel",
                                           Color.FromRgb(0xF3, 0xF4, 0xF6));
        }

        // ---------------- 日志 ----------------

        private void RebuildLog()
        {
            var text = AppHost.Current.Status.LogText ?? "";
            if (text == _lastLogText) return;
            _lastLogText = text;

            var raw = text.Replace("\r", "").Split('\n');
            var lines = new List<(string Time, string Src, string Level, string Msg)>(raw.Length);
            var warns = new List<bool>(raw.Length);
            foreach (var r in raw)
            {
                var line = r.TrimEnd();
                if (line.Length == 0) continue;
                var m = LineRe.Match(line);
                var time = m.Success ? m.Groups[1].Value : "";
                // 日志文件里带 [UI] 来源标签，界面这份文本没带，来源统一按 UI 显示。
                var src = m.Success && m.Groups[2].Success ? m.Groups[2].Value : "UI";
                var msg = m.Success ? m.Groups[3].Value : line;
                var warn = LooksWarn(msg);
                lines.Add((time, src, warn ? "WARN" : "INFO", msg));
                warns.Add(warn);
            }

            // 裁剪到最近 MaxRows 行
            if (lines.Count > MaxRows)
            {
                lines.RemoveRange(0, lines.Count - MaxRows);
                warns.RemoveRange(0, warns.Count - MaxRows);
            }

            // 只追加：新行数比已显示多、且已显示的那部分仍是同一条内容，就只补尾巴。
            var appendOnly = _shownCount > 0 && lines.Count >= _shownCount;
            if (appendOnly)
            {
                for (int i = 0; i < _shownCount && appendOnly; i++)
                {
                    if (!SameLine(_logLines[i], lines[i])) appendOnly = false;
                }
            }

            if (!appendOnly)
            {
                LogRows.Children.Clear();
                _logLines.Clear();
                _logWarn.Clear();
                _shownCount = 0;
            }

            for (int i = _shownCount; i < lines.Count; i++)
            {
                LogRows.Children.Add(BuildLogRow(lines[i], warns[i]));
                _logLines.Add(lines[i]);
                _logWarn.Add(warns[i]);
            }
            _shownCount = lines.Count;

            LogEmpty.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!appendOnly)
                LogScroll.ScrollToEnd();
        }

        private static bool SameLine((string Time, string Src, string Level, string Msg) a,
                                     (string Time, string Src, string Level, string Msg) b)
            => a.Time == b.Time && a.Msg == b.Msg && a.Src == b.Src;

        /// <summary>失败 / 超时 / 无应答这类算 WARN，其余 INFO（日志行本身没有级别字段）。</summary>
        private static bool LooksWarn(string msg)
            => msg.Contains("失败", StringComparison.Ordinal)
               || msg.Contains("错误", StringComparison.Ordinal)
               || msg.Contains("超时", StringComparison.Ordinal)
               || msg.Contains("无应答", StringComparison.Ordinal)
               || msg.Contains("WARN", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("ERR", StringComparison.OrdinalIgnoreCase);

        private FrameworkElement BuildLogRow((string Time, string Src, string Level, string Msg) line, bool warn)
        {
            var grid = new Grid();
            var widths = new[] { 0.8, 0.5, 0.5, 5.0 };
            foreach (var w in widths)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });

            var time = new TextBlock
            {
                Text = line.Time,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Foreground = (Brush)FindResource("Ui.Text.Tertiary"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(time, 0);
            grid.Children.Add(time);

            var level = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(6, 1, 6, 1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = UiResControl.Brush(warn ? "Ui.State.Warn.Soft" : "Ui.Surface.Panel",
                                     warn ? Color.FromRgb(0xFD, 0xF3, 0xE4) : Color.FromRgb(0xF3, 0xF4, 0xF6)),
                Child = new TextBlock
                {
                    Text = line.Level,
                    FontSize = 10.5,
                    FontFamily = new FontFamily("Consolas"),
                    Foreground = UiResControl.Brush(warn ? "Ui.State.Warn" : "Ui.Text.Tertiary",
                                         warn ? Color.FromRgb(0xD9, 0x88, 0x0B) : Colors.Gray)
                }
            };
            Grid.SetColumn(level, 1);
            grid.Children.Add(level);

            var src = new TextBlock
            {
                Text = line.Src.Length == 0 ? "—" : line.Src,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Foreground = (Brush)FindResource("Ui.Text.Tertiary"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(src, 2);
            grid.Children.Add(src);

            var msg = new TextBlock
            {
                Text = line.Msg,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = line.Msg,
                Margin = new Thickness(0, 0, 6, 0)
            };
            Grid.SetColumn(msg, 3);
            grid.Children.Add(msg);

            return new Border
            {
                Padding = new Thickness(12, 0, 12, 0),
                Height = 30,
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = (Brush)FindResource("Ui.Line.Border"),
                Child = grid
            };
        }

        private void OpenLogFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                var dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ui", "logs");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppHost.Current.Status.AppendLog($"打开日志目录失败：{ex.Message}");
            }
        }
    }
}
