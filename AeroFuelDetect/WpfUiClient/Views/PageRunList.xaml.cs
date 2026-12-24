using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WpfAppUI.Localization;
using WpfAppUI.Services;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 试验列表（原 Form1A 五点按钮页，2026-12-24 批 2-B-5 按原型 tests 重排）。
    ///
    /// 数据口径（用户定）：扫目录文件名，一个文件一行，不建索引、不按样品去重：
    ///   - Ui\data\RYDATA\*.xlsx  → 一行（文件名 yyyyMMdd_HHmmss_类型）；
    ///   - Ui\data\RYREPT2\*.xlsx → 同一时间戳有报告，该行状态记「完成」，否则「仅数据」。
    /// 行内「打开」按原型跳页：有报告的进结果页，没有的进样品测试页（都带当前 item 参数，
    /// 四流程页入口因此不丢）。页内不读写试验数据，只做列表与跳转。
    /// </summary>
    public partial class PageRunList : Page
    {
        private static readonly Regex StampRe = new Regex(@"(\d{8}_\d{6})", RegexOptions.Compiled);

        /// <summary>表里的一行（一个数据文件）。</summary>
        private sealed class RunItem
        {
            public string No = "";          // 20261223_162326
            public string Kind = "";        // 热流校准 / 热电偶校准 / 数据 …
            public string Sample = "—";     // 样品名称（从同一时间戳的报告文件名里取；没有就是占位横杠）
            public DateTime At = DateTime.MinValue;
            public string Started = "";
            public bool HasReport;
            public string DataPath = "";
        }

        private readonly string _item;
        private readonly List<RunItem> _rows = new List<RunItem>();
        private bool _ready;

        public PageRunList()
        {
            InitializeComponent();
            var it = AppHost.Current.Nav.Get("item");
            _item = string.IsNullOrEmpty(it) ? "hose2" : it;

            ApplyLang();
            StatusFilter.SelectedIndex = 0;   // 触发一次 SelectionChanged，_ready 为 false 时只重画空表

            Loaded += (_, _) =>
            {
                ApplyLang();
                Scan();
                Lang.Changed += OnLangChanged;
            };
            Unloaded += (_, _) => Lang.Changed -= OnLangChanged;
        }

        private void OnLangChanged(object? s, EventArgs e) => ApplyLang();

        private void ApplyLang()
        {
            CardTitle.Text = T("试验列表", "Test Runs");
            ThNo.Text = T("试验编号", "Run No.");
            ThKind.Text = T("试验类型", "Test Type");
            ThSample.Text = T("样品名称", "Sample");
            ThStarted.Text = T("开始时间", "Started");
            ThReport.Text = T("报告", "Report");
            ThStatus.Text = T("状态", "Status");
            BtnNewText.Text = T("＋ 新建试验", "＋ New Test");
            EmptyHint.Text = T("没有匹配的试验文件。", "No matching run files.");
            FootHint.Text = T("数据来自 Ui\\data\\RYDATA，一个文件一行；同一时间戳在 RYREPT2 里有报告即记「完成」。",
                              "Rows come from Ui\\data\\RYDATA, one row per file; a report with the same timestamp in RYREPT2 marks the run Done.");

            var keep = StatusFilter.SelectedIndex;
            StatusFilter.ItemsSource = new[] { T("全部", "All"), T("完成", "Done"), T("仅数据", "Data only") };
            StatusFilter.SelectedIndex = keep < 0 ? 0 : keep;

            Rebuild();
        }

        /// <summary>扫两处目录，按文件名时间戳倒序排（一个文件一行）。</summary>
        private void Scan()
        {
            _rows.Clear();

            var reportStamps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var reportSamples = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in Directory.GetFiles(ReportService.ReportDir, "*.xlsx"))
                {
                    if (Path.GetFileName(p).StartsWith("~$", StringComparison.Ordinal)) continue;
                    var stem = Path.GetFileNameWithoutExtension(p);
                    var st = StampOf(stem);
                    if (st.Length == 0) continue;
                    reportStamps.Add(st);
                    // 报告文件名：报告类型_样品名称_时间戳 → 中段就是样品名称（旧文件没有这一段）
                    var head = stem.Substring(0, stem.IndexOf(st, StringComparison.Ordinal)).TrimEnd('_');
                    var cut = head.IndexOf('_');
                    if (cut > 0 && cut < head.Length - 1) reportSamples[st] = head.Substring(cut + 1).Trim();
                }
            }
            catch (Exception)
            {
                // 报告目录读不到只是少一列「有报告」，不影响列表其余部分。
            }

            try
            {
                foreach (var p in Directory.GetFiles(ReportService.DataDir, "*.xlsx"))
                {
                    var stem = Path.GetFileNameWithoutExtension(p);
                    var stamp = StampOf(stem);
                    if (stamp.Length == 0) stamp = stem;           // 名字不带时间戳也照原样列出来
                    var at = ParseStamp(stamp) ?? File.GetLastWriteTime(p);
                    _rows.Add(new RunItem
                    {
                        No = stamp,
                        Kind = KindOf(stem, stamp),
                        At = at,
                        Started = at.ToString("yyyy-MM-dd HH:mm"),
                        HasReport = reportStamps.Contains(stamp),
                        Sample = reportSamples.TryGetValue(stamp, out var sn) && sn.Length > 0 ? sn : "—",
                        DataPath = p
                    });
                }
            }
            catch (Exception)
            {
                // 数据目录不存在（全新装机）时列表为空，页面显示空提示。
            }

            _rows.Sort((a, b) => b.At.CompareTo(a.At));
            Rebuild();
        }

        /// <summary>按搜索框与状态筛选重画表体。</summary>
        private void Rebuild()
        {
            if (RowHost == null) return;

            var key = (SearchBox?.Text ?? "").Trim();
            var st = StatusFilter?.SelectedIndex ?? 0;
            var shown = _rows.Where(r =>
                    (key.Length == 0
                     || r.No.Contains(key, StringComparison.OrdinalIgnoreCase)
                     || r.Kind.Contains(key, StringComparison.OrdinalIgnoreCase)
                     || r.Sample.Contains(key, StringComparison.OrdinalIgnoreCase))
                    && (st == 0 || (st == 1 && r.HasReport) || (st == 2 && !r.HasReport)))
                .ToList();

            RowHost.Children.Clear();
            foreach (var r in shown) RowHost.Children.Add(BuildRow(r));

            EmptyHint.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _ready = true;
        }

        /// <summary>一行：编号 / 类型 / 样品名称 / 开始时间 / 报告 / 状态 / 打开（列宽与 XAML 表头一致）。</summary>
        private FrameworkElement BuildRow(RunItem r)
        {
            var grid = new Grid();
            var widths = new[] { 1.1, 1.0, 1.1, 1.05, 0.65, 0.9, 0.6 };
            foreach (var w in widths)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });
            // 七列全部按比例分，不留固定宽，窗口变窄时整体压缩（见 XAML 表头注释）

            var no = new TextBlock
            {
                Text = r.No,
                FontFamily = MonoFont(),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(no, 0);
            grid.Children.Add(no);

            var kind = new TextBlock
            {
                Text = r.Kind,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(kind, 1);
            grid.Children.Add(kind);

            var sample = new TextBlock
            {
                Text = r.Sample,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 6, 0)
            };
            Grid.SetColumn(sample, 2);
            grid.Children.Add(sample);

            var started = new TextBlock
            {
                Text = r.Started,
                FontSize = 12,
                Foreground = BrushOr("Gray.Text.Brush", Colors.Gray),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(started, 3);
            grid.Children.Add(started);

            var reports = new TextBlock
            {
                Text = r.HasReport ? T("有", "Yes") : "—",
                FontSize = 12,
                Foreground = r.HasReport ? BrushOr("Ui.Success.Brush", Colors.SeaGreen) : BrushOr("Gray.Text.Brush", Colors.Gray),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(reports, 4);
            grid.Children.Add(reports);

            var tag = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(8, 2, 8, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = r.HasReport
                    ? BrushOr("Ui.Tag.Success.Background", Color.FromRgb(0xE8, 0xF6, 0xEE))
                    : BrushOr("Panel.Background.Brush", Color.FromRgb(0xF3, 0xF4, 0xF6)),
                Child = new TextBlock
                {
                    Text = r.HasReport ? T("完成", "Done") : T("仅数据", "Data only"),
                    FontSize = 11.5,
                    Foreground = r.HasReport
                        ? BrushOr("Ui.Success.Brush", Colors.SeaGreen)
                        : BrushOr("Gray.Text.Brush", Colors.Gray)
                }
            };
            Grid.SetColumn(tag, 5);
            grid.Children.Add(tag);

            var open = new Button
            {
                Content = T("打开", "Open"),
                FontSize = 12,
                Padding = new Thickness(9, 3, 9, 3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = r
            };
            open.Click += (_, _) => GoRun(r);
            Grid.SetColumn(open, 6);
            grid.Children.Add(open);

            // 整行可点（用户口径 2026-12-24）：鼠标变手形、悬停给一层浅底，
            // 点行头和点「打开」按钮是同一个动作；按钮自己吃掉点击，不会连跳两次。
            var row = new Border
            {
                Padding = new Thickness(12, 0, 12, 0),
                Height = 36,
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = BrushOr("Divider.Line.Brush", Color.FromRgb(0xE5, 0xE7, 0xEB)),
                Child = grid,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };
            // 悬停底用原型 table.tbl tbody tr:hover 的 --panel 色（令牌 Ui.Nav.Item.Hover.Background，深浅主题自动跟随）
            var hover = BrushOr("Ui.Nav.Item.Hover.Background", Color.FromRgb(0xF7, 0xF8, 0xFA));
            row.MouseEnter += (_, _) => row.Background = hover;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, e) => { GoRun(r); e.Handled = true; };
            return row;
        }

        /// <summary>行「打开」：有报告的进结果页，没有的进样品测试页（原型 data-act=open-run）。</summary>
        private void GoRun(RunItem r)
        {
            var target = r.HasReport ? "PageResult" : "PageSampleRun";
            AppHost.Current.Nav.Go(this, target, "item=" + _item);
        }

        private void GoNew(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageNewTest");

        private void OnFilterChanged(object s, SelectionChangedEventArgs e)
        {
            if (_ready) Rebuild();
        }

        private void OnFilterChanged(object s, TextChangedEventArgs e)
        {
            if (_ready) Rebuild();
        }

        // ---------------- 文件名解析 ----------------

        private static string StampOf(string stem)
        {
            var m = StampRe.Match(stem);
            return m.Success ? m.Groups[1].Value : "";
        }

        private static DateTime? ParseStamp(string stamp)
            => DateTime.TryParseExact(stamp, "yyyyMMdd_HHmmss", null,
                   System.Globalization.DateTimeStyles.None, out var at) ? at : (DateTime?)null;

        /// <summary>类型名 = 去掉前缀时间戳剩下的部分；没有后缀就当「数据」。</summary>
        private static string KindOf(string stem, string stamp)
        {
            if (stamp.Length > 0 && stem.StartsWith(stamp, StringComparison.Ordinal))
            {
                var rest = stem.Substring(stamp.Length).TrimStart('_', '-', ' ');
                if (rest.Length > 0) return rest.Replace('_', ' ');
            }
            return stem.Length == 0 ? "数据" : "数据";
        }

        // ---------------- 资源取色 ----------------

        private FontFamily MonoFont()
        {
            var o = TryFindResource("Font.Mono.Family");
            return o is FontFamily f ? f : new FontFamily("Consolas");
        }

        private Brush BrushOr(string key, Color fallback)
        {
            var o = TryFindResource(key);
            return o is Brush b ? b : new SolidColorBrush(fallback);
        }

        private static string T(string zh, string en) => Lang.IsEnglish ? en : zh;
    }
}
