// =============================================================================
// PageRunList：试验列表（试验实例口径，2026-12-24 批 6-2）
//   数据源 = RunService.Items（一条试验实例一行），不再扫 RYDATA 文件名：
//     内存是唯一真源，RunService.Changed 一到就重画；冷启动扫一次盘，右侧「刷新」按钮兜底。
//   状态词表：未开始 / 进行中 / 已完成 / 已中止 / 已中断（词表可扩展，见 RunState）。
//   点击规则（用户口径）：
//     有试验在跑  → 点任何一行都进那条正在跑的运行页，并提示「当前有试验正在运行」；
//     没有在跑    → 未开始进信息页（只填表），已完成/已中止/已中断进结果页（只读历史数据）。
//   校准（热电偶/热流）不建实例，所以本表只有样品测试。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WpfAppUI.Localization;
using WpfAppUI.Services;
using WpfAppUI.Control;

using WpfAppUI.Model;
namespace WpfAppUI.Pages
{
    public partial class PageRunList : Page
    {
        private const string DefaultItem = "hose2";

        private readonly RunService _runs;
        private IDisposable? _tick;
        /// <summary>进行中那一行的「时长」文本块，每秒只改这一格，不整表重画。</summary>
        private readonly Dictionary<string, TextBlock> _durationCells = new(StringComparer.Ordinal);
        private bool _ready;
        private bool _hooked;

        public PageRunList()
        {
            InitializeComponent();
            _runs = AppHost.Current.Runs;

            ApplyLang();
            StatusFilter.SelectedIndex = 0;   // 触发一次 SelectionChanged，_ready 为 false 时只记选择

            // 进行中那一行的时长每秒走一格；没有在跑就什么都不做（不扫盘、不重建表）。

            Loaded += (_, _) =>
            {
                ApplyLang();
                if (!_hooked) { _runs.Changed += OnRunsChanged; _hooked = true; }
                Rebuild();
                _tick ??= Services.TickService.Current.Subscribe(TickRunning);   // 1 秒心跳走全局 TickService
                Lang.Changed += OnLangChanged;
            };
            Unloaded += (_, _) => { _tick?.Dispose(); _tick = null; Lang.Changed -= OnLangChanged; };
        }

        private void OnLangChanged(object? s, EventArgs e) => ApplyLang();

        private void OnRunsChanged()
        {
            var app = Application.Current;
            if (app is not null && !app.Dispatcher.CheckAccess()) { app.Dispatcher.BeginInvoke(new Action(Rebuild)); return; }
            Rebuild();
        }

        private void ApplyLang()
        {
            CardTitle.Text = T("试验列表", "Test Runs");
            ThNo.Text = T("试验编号", "Run No.");
            ThKind.Text = T("试验类型", "Test Type");
            ThSample.Text = T("样品名称", "Sample");
            ThSpec.Text = T("规格型号", "Spec");
            ThOperator.Text = T("操作员", "Operator");
            ThStarted.Text = T("开始时间", "Started");
            ThDuration.Text = T("时长", "Duration");
            ThReport.Text = T("报告", "Report");
            ThStatus.Text = T("状态", "Status");
            BtnNewText.Text = T("＋ 新建试验", "＋ New Test");
            RefreshBtn.Content = T("刷新", "Refresh");
            EmptyHint.Text = T("还没有试验记录。", "No test runs yet.");
            FootHint.Text = T("一条试验一行（Ui\\data\\runs 下每个实例一份 run.json）；校准不是试验，不进本表。",
                              "One row per run instance (one run.json under Ui\\data\\runs); calibration is not a run and stays out of this table.");

            var keep = StatusFilter.SelectedIndex;
            StatusFilter.ItemsSource = new[]
            {
                T("全部", "All"),
                T(RunState.Zh(RunState.New), "Not started"),
                T(RunState.Zh(RunState.Running), "Running"),
                T(RunState.Zh(RunState.Completed), "Done"),
                T(RunState.Zh(RunState.Abnormal), "Abnormal"),
                T(RunState.Zh(RunState.Aborted), "Aborted"),
                T(RunState.Zh(RunState.Interrupted), "Interrupted")
            };
            StatusFilter.SelectedIndex = keep < 0 ? 0 : keep;

            Rebuild();
        }

        /// <summary>按搜索框与状态筛选重画表体；进行中的那条永远置顶，其余按创建时间倒序。</summary>
        private void Rebuild()
        {
            if (RowHost == null) return;

            _durationCells.Clear();
            var key = (SearchBox?.Text ?? "").Trim();
            var st = StatusFilter?.SelectedIndex ?? 0;
            var wanted = st switch
            {
                1 => RunState.New,
                2 => RunState.Running,
                3 => RunState.Completed,
                4 => RunState.Abnormal,
                5 => RunState.Aborted,
                6 => RunState.Interrupted,
                _ => ""
            };

            var shown = _runs.Items
                .Where(r => wanted.Length == 0 || r.State == wanted)
                .Where(r => key.Length == 0
                            || r.RunId.Contains(key, StringComparison.OrdinalIgnoreCase)
                            || r.KindText.Contains(key, StringComparison.OrdinalIgnoreCase)
                            || (r.Sample ?? "").Contains(key, StringComparison.OrdinalIgnoreCase)
                            || SpecOf(r).Contains(key, StringComparison.OrdinalIgnoreCase)
                            || OperatorOf(r).Contains(key, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.State == RunState.Running)     // 进行中置顶
                .ThenByDescending(r => CreatedAt(r))
                .ToList();

            RowHost.Children.Clear();
            foreach (var r in shown) RowHost.Children.Add(BuildRow(r));

            EmptyHint.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // 有试验在跑时不允许新建（用户口径：先跑完再建），按钮直接置灰。
            var busy = _runs.Running is not null;
            BtnNew.IsEnabled = !busy;
            BtnNew.ToolTip = busy ? T("当前有试验正在运行，结束后再新建。", "A run is in progress; finish it before creating a new one.") : null;

            _ready = true;
        }

        private static DateTime CreatedAt(TestRunModel r)
            => DateTime.TryParse(r.CreatedAt, out var at) ? at : DateTime.MinValue;

        private static DateTime? StartedAt(TestRunModel r)
            => DateTime.TryParse(r.StartedAt ?? r.CreatedAt, out var at) ? at : (DateTime?)null;

        /// <summary>进行中那条的时长每秒重算一次（只改一格文本）。</summary>
        private void TickRunning()
        {
            var run = _runs.Running;
            if (run is null) return;
            var cell = _durationCells.TryGetValue(run.RunId, out var t) ? t : null;
            if (cell is null) return;
            var started = StartedAt(run);
            if (started is null) return;
            var span = DateTime.Now - started.Value;
            if (span.TotalSeconds < 0) span = TimeSpan.Zero;
            cell.Text = span.ToString(@"hh\:mm\:ss");
        }

        /// <summary>一行：编号 / 类型 / 样品 / 规格型号 / 操作员 / 开始 / 时长 / 报告 / 状态 / 打开（列宽与 XAML 表头一致）。</summary>
        private FrameworkElement BuildRow(TestRunModel r)
        {
            var grid = new Grid();
            var widths = new[] { 1.0, 0.85, 0.95, 0.95, 0.65, 1.35, 0.7, 0.45, 0.75, 0.5 };
            foreach (var w in widths)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });

            var no = new TextBlock
            {
                Text = r.RunId,
                FontFamily = UiResControl.Mono,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(no, 0);
            grid.Children.Add(no);

            var kind = new TextBlock
            {
                Text = r.KindText,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(kind, 1);
            grid.Children.Add(kind);

            var sample = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(r.Sample) ? "—" : r.Sample,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 6, 0)
            };
            Grid.SetColumn(sample, 2);
            grid.Children.Add(sample);

            var spec = new TextBlock
            {
                Text = SpecOf(r).Length == 0 ? "—" : SpecOf(r),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 6, 0)
            };
            Grid.SetColumn(spec, 3);
            grid.Children.Add(spec);

            var op = new TextBlock
            {
                Text = OperatorOf(r).Length == 0 ? "—" : OperatorOf(r),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 6, 0)
            };
            Grid.SetColumn(op, 4);
            grid.Children.Add(op);

            var started = new TextBlock
            {
                Text = r.StartedText,
                FontSize = 12,
                Foreground = UiResControl.Brush("Ui.Text.Tertiary", Color.FromRgb(0x8A,0x90,0x99)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(started, 5);
            grid.Children.Add(started);

            // 时长：进行中按现在实时算（TickRunning 每秒改这一格），未开始留占位，其余用落盘的 durationSec。
            var durationText = r.State == RunState.Running
                ? LiveDuration(r)
                : r.State == RunState.New ? "—" : r.DurationText;
            var duration = new TextBlock
            {
                Text = durationText,
                FontFamily = UiResControl.Mono,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = UiResControl.Brush("Ui.Text.Secondary", Color.FromRgb(0x5A,0x62,0x6B))
            };
            Grid.SetColumn(duration, 6);
            grid.Children.Add(duration);
            if (r.State == RunState.Running) _durationCells[r.RunId] = duration;

            var hasReport = !string.IsNullOrWhiteSpace(r.Report);
            var reports = new TextBlock
            {
                Text = hasReport ? T("有", "Yes") : "—",
                FontSize = 12,
                Foreground = hasReport ? UiResControl.Brush("Ui.State.Ok", Colors.SeaGreen) : UiResControl.Brush("Ui.Text.Tertiary", Color.FromRgb(0x8A,0x90,0x99)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(reports, 7);
            grid.Children.Add(reports);

            var tag = new UiTagControl
            {
                Text = RunState.Zh(r.State),
                State = TagState(r.State),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(tag, 8);
            grid.Children.Add(tag);

            var open = new Button
            {
                Content = T("打开", "Open"),
                Height = 24,
                FontSize = 11.5,
                Padding = new Thickness(9, 0, 9, 0),
                Style = TryFindResource("UiBtnGhost") as Style,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            open.Click += (_, _) => OpenRun(r);
            Grid.SetColumn(open, 9);
            grid.Children.Add(open);

            // 整行可点（用户口径 2026-12-24）：鼠标变手形、悬停给一层浅底；
            // 点行头和点「打开」按钮是同一个动作，按钮自己吃掉点击，不会连跳两次。
            var row = new Border
            {
                Padding = new Thickness(12, 0, 12, 0),
                Height = 36,
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = UiResControl.Brush("Ui.Line.Border", Color.FromRgb(0xE5, 0xE7, 0xEB)),
                Child = grid,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };
            var hover = UiResControl.Brush("Ui.Surface.Nav.Hover", Color.FromRgb(0xF7, 0xF8, 0xFA));
            row.MouseEnter += (_, _) => row.Background = hover;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, e) => { OpenRun(r); e.Handled = true; };
            return row;
        }

        private string LiveDuration(TestRunModel r)
        {
            var started = StartedAt(r);
            if (started is null) return "—";
            var span = DateTime.Now - started.Value;
            if (span.TotalSeconds < 0) span = TimeSpan.Zero;
            return span.ToString(@"hh\:mm\:ss");
        }

        /// <summary>规格型号：信息页「规格型号」写进实例 basic 的 SCANSHUC3。</summary>
        private static string SpecOf(TestRunModel r)
            => (r.Basic.TryGetValue("SCANSHUC3", out var v) ? v : "").Trim();

        /// <summary>操作员：信息页「操作员」写进实例 basic 的 SCANSHUC41（老数据没有就显示 —）。</summary>
        private static string OperatorOf(TestRunModel r)
            => (r.Basic.TryGetValue("SCANSHUC41", out var v) ? v : "").Trim();

        // 胶囊配色贴原型：进行中=绿、已完成=蓝、异常=红、已中止=红、中断=橙、未开始=无底
        private static string TagState(string state) => state switch
        {
            RunState.Running => "ok",
            RunState.Completed => "acc",
            RunState.Abnormal => "err",
            RunState.Aborted => "err",
            RunState.Interrupted => "warn",
            _ => "none"
        };

        /// <summary>
        /// 点击规则（用户口径）：有试验在跑时点任何一行都回那条运行页；
        /// 没有在跑时才按状态分流：未开始 → 信息页，进行中 → 运行页，其余终态 → 结果页。
        /// </summary>
        private void OpenRun(TestRunModel r)
        {
            var running = _runs.Running;
            if (running is not null && !string.Equals(running.RunId, r.RunId, StringComparison.Ordinal))
            {
                AppHost.Current.Nav.Toast(T("当前有试验正在运行，已跳到运行页。结束或停止后再看其它试验。",
                                            "A run is in progress; jumped to its run page. Stop it before opening other runs."));
                AppHost.Current.Nav.Go(this, "PageSampleRun", "item=" + DefaultItem + "&run=" + running.RunId);
                return;
            }

            // 进行中的那条：直接进运行页（2026-12-25 用户口径），进度、读数、步骤只在这里看。
            if (r.State == RunState.Running)
            {
                AppHost.Current.Nav.Go(this, "PageSampleRun", "item=" + DefaultItem + "&run=" + r.RunId);
                return;
            }

            if (r.State == RunState.New)
                AppHost.Current.Nav.Go(this, "PageBasicInfo", "item=" + DefaultItem + "&run=" + r.RunId);
            else
                AppHost.Current.Nav.Go(this, "PageResult", "item=" + DefaultItem + "&run=" + r.RunId);
        }

        private void GoNew(object s, RoutedEventArgs e)
        {
            var running = _runs.Running;
            if (running is not null)
            {
                AppHost.Current.Nav.Toast(T("当前有试验正在运行，不能新建。", "A run is in progress; cannot create a new one."));
                return;
            }
            AppHost.Current.Nav.Go(this, "PageNewTest");
        }

        private void OnRefresh(object s, RoutedEventArgs e)
        {
            _runs.Load();          // 冷启动扫盘的兜底：手动重扫 runs 目录
            Rebuild();
            AppHost.Current.Status.AppendLog("试验列表已刷新（重扫 Ui\\data\\runs）");
        }

        private void OnFilterChanged(object s, SelectionChangedEventArgs e)
        {
            if (_ready) Rebuild();
        }

        private void OnFilterChanged(object s, TextChangedEventArgs e)
        {
            if (_ready) Rebuild();
        }

        // ---------------- 资源取色 ----------------

        private static string T(string zh, string en) => Lang.IsEnglish ? en : zh;
    }
}
