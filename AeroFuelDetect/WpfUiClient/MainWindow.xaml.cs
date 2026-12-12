// =============================================================================
// 主窗口（应用外壳）：顶栏（标题 / 面包屑 / 语言 / 主题 / 状态）、
// 左侧导航树、页面宿主 Frame、底部状态栏。
//
// 几个定时器（都跑在 UI 线程）：
//   _pollTimer  拉快照与日志（CoreBridge.PullAsync，300ms 一次；
//               快照对外发布另有 1 秒节流，见 CoreBridge）
//   表格行不再用定时器：收满 1 秒的样本（按帧时间戳）就在 CoreBridge 里直接插一行
//   _msgTimer   状态栏提示的自动消失
//
// 语言切换：Lang.Changed 触发 UpdateChrome + RefreshLangTexts，
// 后者除了重新 Apply 当前页，还会调页面实现的 ILangRefresh.RefreshLang()，
// 以及 MainViewModel.RefreshLang()——因为代码里拼出来的文字不会自动重算。
//
// --smoke 模式：启动后自动遍历所有页面（含中英双语切换）并把结果写到 bin\smoke.txt，
// 用于改完代码后的无人值守自检。页面清单见 BeginSmoke()，删页时要同步删条目。
// =============================================================================
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Threading.Tasks;
using System.Windows.Threading;
using WpfAppUI.Interop;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;
using WpfAppUI.Views;

namespace WpfAppUI
{
    /// <summary>
    /// Application shell: top bar (title / breadcrumb / language / theme / state),
    /// left navigation tree, page host frame and a status bar. CommonLib.dll is
    /// loaded in this process and polled; there is no service and no pipe.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly DispatcherTimer _pollTimer;
        private readonly DispatcherTimer _msgTimer;
        private bool _syncing;
        private string _message = string.Empty;
        private bool _closeConfirmed;
        private readonly bool _smokeMode;

        public MainWindow()
        {
            InitializeComponent();
            _smokeMode = Environment.GetCommandLineArgs().Contains("--smoke");

            Nav.Attach(this);
            ContentFrame.Navigated += FrameNavigated;

            if (DataContext is MainViewModel vm)
            {
                vm.AppendLog("WPF 客户端启动");
            }
            Loaded += async (_, _) =>
            {
                if (DataContext is MainViewModel mainVm)
                    await CoreBridge.StartAsync(mainVm);
            };

            // 采集快照 300 ms 一次（C++ 侧也是 300 ms 读 PLC）。
            // 表格行不靠定时器：CoreBridge 按帧时间戳攒满 1 秒就插一行（见 FlushSecondRow 说明）。
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _pollTimer.Tick += async (_, _) =>
            {
                if (DataContext is MainViewModel v) await CoreBridge.PullAsync(v);
            };
            _pollTimer.Start();

            _msgTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _msgTimer.Tick += (_, _) =>
            {
                _msgTimer.Stop();
                _message = string.Empty;
                StatusMsg.Text = Lang.Key("app.status");
            };

            LangBox.SelectedIndex = 0;
            Lang.Changed += (_, _) =>
            {
                UpdateChrome();
                RefreshLangTexts();
            };
            UpdateChrome();
            // 校准流程「继续热流校准 / 回原点」的选择弹窗只在这里订阅一次。
            // 页面每导航一次就 new 一个实例，若挂在页面上，旧实例不会退订，
            // 同一时刻就会弹出两个对话框、要点两次。
            TestFlowEngine.Instance.ChoiceRequested += OnCalChoiceRequested;
            Nav.Go(null, "PageStatus");

            if (_smokeMode) BeginSmoke();
        }

        private bool _calChoiceOpen;

        /// <summary>热电偶段烧完：引擎在后台线程触发，切回 UI 线程弹一次选择框。</summary>
        private void OnCalChoiceRequested()
        {
            var app = Application.Current;
            if (app is null) return;
            app.Dispatcher.BeginInvoke(new Action(ShowCalChoiceDialog));
        }

        private void ShowCalChoiceDialog()
        {
            if (_calChoiceOpen) return;     // 同一次等待只弹一个框
            _calChoiceOpen = true;
            try
            {
                var vm = DataContext as MainViewModel;
                var dlg = new Window
                {
                    Title = Localization.Lang.Translate("热电偶校准完成"),
                    Owner = this,
                    SizeToContent = SizeToContent.WidthAndHeight,
                    ResizeMode = ResizeMode.NoResize,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    ShowInTaskbar = false,
                    Icon = Icon
                };
                var panel = new StackPanel { Margin = new Thickness(18) };
                panel.Children.Add(new TextBlock
                {
                    Text = Localization.Lang.Translate("热电偶段已烧完。\n要继续跑热流校准，还是现在回原点？"),
                    Margin = new Thickness(0, 0, 0, 14),
                    TextWrapping = TextWrapping.Wrap
                });
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                var goHeat = new Button { Content = Localization.Lang.Translate("继续热流校准"), MinWidth = 130, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 10, 0) };
                var goOrigin = new Button { Content = Localization.Lang.Translate("回原点"), MinWidth = 90, Padding = new Thickness(8, 3, 8, 3) };
                bool continueHeat = false;
                goHeat.Click += (_, _) => { continueHeat = true; dlg.Close(); };
                goOrigin.Click += (_, _) => { continueHeat = false; dlg.Close(); };
                buttons.Children.Add(goHeat);
                buttons.Children.Add(goOrigin);
                panel.Children.Add(buttons);
                dlg.Content = panel;

                dlg.ShowDialog();

                if (continueHeat)
                {
                    if (!TestFlowEngine.Instance.ChooseContinueHeat())
                        vm?.AppendLog("选择继续热流校准失败：流程已不在等待选择状态。");
                }
                else
                {
                    if (!TestFlowEngine.Instance.ChooseOrigin())
                        vm?.AppendLog("选择回原点失败：流程已不在等待选择状态。");
                }
            }
            finally
            {
                _calChoiceOpen = false;
            }
        }
        /// <summary>
        /// Internal navigation self-check (WpfAppUI.exe --smoke): walks every page,
        /// switches the language both ways and writes smoke.txt. Any exception is
        /// recorded instead of killing the process.
        /// </summary>
        private void BeginSmoke()
        {
            var steps = new (string View, string Query)[]
            {
                ("PageStatus", ""),
                ("PageAForm4", ""),
                ("PageForm6", ""),
                ("PageForm1A", "item=hose2"),
                ("PageForm1B", "item=hose2"),
                ("PageLocation", "item=hose2"),
                ("PageForm1D", "item=hose2"),
                ("PageForm1A", "item=insulation"),
                ("PageAcqParams", ""),
                ("PageTrend", ""),
                ("PageTrendZoom", ""),
                ("PageThermoCal", "item=hose2"),
                ("PageAForm4", "")
            };

            var report = new System.Text.StringBuilder();
            int i = 0;
            bool navigationPending = false;
            object? previousContent = null;
            string expectedView = "";
            int waitTicks = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            timer.Tick += (_, _) =>
            {
                try
                {
                    if (navigationPending)
                    {
                        var content = ContentFrame.Content;
                        if (!ReferenceEquals(content, previousContent) &&
                            content?.GetType().Name == expectedView)
                        {
                            var completedStep = steps[i];
                            report.AppendLine($"OK   {completedStep.View} {completedStep.Query} -> {expectedView} | {Crumb.Text}");
                            if (i is 9 or 11 or 12)
                            {
                                report.AppendLine("    " + Lang.Current + " texts: " + SampleTexts(content as DependencyObject));
                            }
                            i++;
                            navigationPending = false;
                        }
                        else if (++waitTicks >= 75)
                        {
                            var missedStep = steps[i];
                            var shown = content?.GetType().Name ?? "null";
                            report.AppendLine($"MISS {missedStep.View} {missedStep.Query} -> {shown} | {Crumb.Text}");
                            i++;
                            navigationPending = false;
                        }
                        return;
                    }

                    if (i >= steps.Length)
                    {
                        timer.Stop();
                        VerifyNavigationSmoke(report);
                        return;
                    }

                    if (i == 8)
                    {
                        LangBox.SelectedIndex = 1;
                        report.AppendLine("LANG En ok");
                    }
                    if (i == 10)
                    {
                        LangBox.SelectedIndex = 0;
                        report.AppendLine("LANG Zh ok");
                    }

                    var request = steps[i];
                    previousContent = ContentFrame.Content;
                    expectedView = request.View;
                    waitTicks = 0;
                    navigationPending = true;
                    Nav.Go(null, request.View, request.Query);
                }
                catch (Exception ex)
                {
                    report.AppendLine("FAIL " + ex.GetType().Name + ": " + ex.Message);
                    navigationPending = false;
                    i++;
                }
            };
            timer.Start();
        }

        private async void VerifyNavigationSmoke(System.Text.StringBuilder report)
        {
            try
            {
                var axisTicks = string.Join("|", new[]
                {
                    PageTrend.TimeTickLabel(6240, 1, 0),
                    PageTrend.TimeTickLabel(6240, 2, 0),
                    PageTrend.TimeTickLabel(6240, 3, 0),
                    PageTrend.TimeTickLabel(6240, 4, 0)
                });
                report.AppendLine(axisTicks == "1.6s|3.1s|4.7s|6.2s"
                    ? "OK   X axis tick formatter handles fractional seconds"
                    : "FAIL X axis tick spacing: " + axisTicks);
                report.AppendLine(PageTrend.TimeTickLabel(6240, 0, 0).Length == 8
                    ? "OK   X axis left tick shows start clock (HH:mm:ss)"
                    : "FAIL X axis start clock: " + PageTrend.TimeTickLabel(6240, 0, 0));

                var historyFile = FindSmokeHistoryFile();
                string expectedLastTick = "";
                if (!string.IsNullOrEmpty(historyFile))
                {
                    // 曲线文件解析全在 WPF（TrendCsvStore），不再调 C++。
                    var histPoints = new System.Collections.Generic.List<WpfAppUI.ViewModels.TrendPoint>();
                    var histSource = "";
                    var histError = "";
                    await Task.Run(() =>
                    {
                        if (Services.TrendCsvStore.TryLoadAny(historyFile, out var pts, out var src, out var err))
                        {
                            histPoints.AddRange(pts);
                            histSource = src;
                        }
                        else
                        {
                            histError = err;
                        }
                    });

                    if (histPoints.Count >= 2)
                    {
                        var spanSeconds = (histPoints[histPoints.Count - 1].Ts - histPoints[0].Ts) / 1000.0;
                        expectedLastTick = PageTrend.TimeTickLabel((long)Math.Round(spanSeconds * 1000), 4, histPoints[0].Ts);
                        report.AppendLine(string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "HISTORY FILE source={0} points={1} span={2:0.##}s file={3}",
                            histSource, histPoints.Count, spanSeconds, System.IO.Path.GetFileName(historyFile)));
                    }
                    else
                    {
                        report.AppendLine("FAIL selected history CSV could not be parsed" +
                                          (string.IsNullOrEmpty(histError) ? "" : "：" + histError));
                    }
                }
                else
                {
                    report.AppendLine("SKIP history-file smoke: no complete report CSV fixture");
                }

                await VerifyTrendZoom(report, historyFile);
                await VerifyTrend(report, historyFile, expectedLastTick);
            }
            catch (Exception ex)
            {
                report.AppendLine("FAIL navigation smoke " + ex.GetType().Name + ": " + ex.Message);
                await VerifyTrend(report, "", "");
            }
        }
        private static string FindSmokeHistoryFile()
        {
            // 曲线历史归 WPF：读自己每秒落一行的 curve_*.csv（C++ 不再产任何 CSV）。
            var dataDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Ui", "data", "RYCURVE");
            if (!System.IO.Directory.Exists(dataDir)) return "";
            var files = System.IO.Directory.GetFiles(dataDir, "curve_*.csv");
            Array.Sort(files, (a, b) =>
                System.IO.File.GetLastWriteTimeUtc(b).CompareTo(System.IO.File.GetLastWriteTimeUtc(a)));
            foreach (var file in files)
            {
                int lines = 0;
                // 曲线 CSV 由 WPF 自己边写边追加；用共享读，不能把写入方顶掉。
                using (var fs = new System.IO.FileStream(file, System.IO.FileMode.Open,
                           System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
                using (var reader = new System.IO.StreamReader(fs))
                {
                    while (reader.ReadLine() is not null)
                        if (++lines >= 31) break;
                }
                if (lines >= 31) return file;
            }
            return "";
        }

        private async Task VerifyTrendZoom(System.Text.StringBuilder report, string historyFile)
        {
            Nav.Go(null, "PageTrendZoom");
            await Task.Delay(250);
            if (ContentFrame.Content is not PageTrendZoom page)
            {
                report.AppendLine("FAIL OxyPlot page did not load");
                return;
            }

            if (!string.IsNullOrWhiteSpace(historyFile))
                await page.SelectHistoryFileAsync(historyFile);
            var dataLoaded = string.IsNullOrWhiteSpace(historyFile) || page.DisplayedPointCount >= 2;
            report.AppendLine(page.HasZoomableCharts && dataLoaded
                ? $"OK   OxyPlot charts zoom on X; shared history source loaded ({page.DisplayedPointCount} points)"
                : "FAIL OxyPlot chart configuration or history data");
        }

        private static string SampleTexts(DependencyObject? root)
        {
            var list = new System.Collections.Generic.List<string>();
            void Walk(DependencyObject? node)
            {
                if (node == null || list.Count >= 7) return;
                if (node is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text)) list.Add(tb.Text.Trim());
                if (node is Button b && b.Content is string s && !string.IsNullOrWhiteSpace(s)) list.Add("/" + s);
                foreach (var child in LogicalTreeHelper.GetChildren(node))
                    if (child is DependencyObject d) Walk(d);
            }
            Walk(root);
            return string.Join(" | ", list);
        }

        /// <summary>
        /// Opens the trend page a second time and waits for it to render, so the
        /// smoke report proves the DLL chart series (source=sim/history, point count)
        /// actually reached the WPF view, not just that the page could be created.
        /// </summary>
        private async Task VerifyTrend(System.Text.StringBuilder report, string historyFile, string expectedLastTick)
        {
            Nav.Go(null, "PageTrend", "");

            void SamplePage(string tag)
            {
                try
                {
                    var page = ContentFrame.Content as DependencyObject;
                    var texts = new System.Collections.Generic.List<string>();
                    void Walk(DependencyObject? node)
                    {
                        if (node == null || texts.Count >= 40) return;
                        if (node is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text)) texts.Add(tb.Text.Trim());
                        if (node is RadioButton rb && rb.Content is string s) texts.Add("(" + (rb.IsChecked == true ? "*" : " ") + s + ")");
                        if (node is Button button && button.Content is string buttonText) texts.Add("/" + buttonText);
                        foreach (var child in LogicalTreeHelper.GetChildren(node))
                            if (child is DependencyObject d) Walk(d);
                    }
                    Walk(page);
                    if (!string.IsNullOrEmpty(expectedLastTick))
                    {
                        report.AppendLine(texts.Contains(expectedLastTick)
                            ? "OK   rendered X axis matches the loaded history duration (" + expectedLastTick + ")"
                            : "FAIL rendered X axis does not show loaded history duration (" + expectedLastTick + ")");
                    }
                    report.AppendLine(texts.Contains("/选择历史文件…")
                        ? "OK   manual history file picker is visible"
                        : "FAIL manual history file picker is missing");
                    var vm = (page as FrameworkElement)?.DataContext as MainViewModel;
                    report.AppendLine(tag + " " + (page?.GetType().Name ?? "null") +
                                      " ctx=" + (vm == null ? "null" : "vm") +
                                      " sim=" + (vm?.Simulate.ToString() ?? "-") +
                                      " livePts=" + (vm?.GetTrendSnapshot().Length.ToString() ?? "-") +
                                      " -> " + string.Join(" | ", texts));
                }
                catch (Exception ex)
                {
                    report.AppendLine(tag + " FAIL " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            void Finish()
            {
                report.AppendLine("SMOKE DONE");
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "smoke.txt"), report.ToString());
                Application.Current.Shutdown();
            }

            // First sample: the page as it opens (history/session or synthetic curve).
            // Second sample: after the state poll has reported simulate=false, the page
            // must have followed the live acquisition on its own.
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            t.Tick += async (_, _) =>
            {
                t.Stop();
                if (!string.IsNullOrEmpty(historyFile))
                {
                    if (ContentFrame.Content is PageTrend page)
                        await page.SelectHistoryFileAsync(historyFile);
                    else
                        report.AppendLine("FAIL selected history file could not reach the trend page");
                }
                SamplePage("TREND");
                var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3300) };
                t2.Tick += (_, _) =>
                {
                    t2.Stop();
                    SamplePage("TRENDLIVE");
                    Finish();
                };
                t2.Start();
            };
            t.Start();
        }

        // ---------------- chrome ----------------
        private void UpdateChrome()
        {
            Title = Lang.IsEnglish
                ? "Aircraft Materials Fire Test 2.0"
                : "燃烧试验上位机 - 航空器材料燃烧测试方法 2.0";
            BrandSub.Text = Lang.Key("app.sub");
            MenuTitle.Text = Lang.Key("app.menu");
            LangLabel.Text = Lang.Key("app.lang");
            BtnLight.Content = Lang.Key("app.light");
            BtnDark.Content = Lang.Key("app.dark");
            BtnBack.Content = "←";
            BtnBack.ToolTip = Lang.Key("app.back");
            StatusMsg.Text = _message.Length > 0 ? _message : Lang.Key("app.status");

            BuildTree();
            UpdateCrumb();
            SyncSelection();
        }

        private void UpdateCrumb() => Crumb.Text = Nav.Crumb();

        /// <summary>Called by Nav before the frame swaps its content, so the
        /// breadcrumb and the tree highlight never lag one page behind.</summary>
        public void ReflectNavigation()
        {
            UpdateCrumb();
            SyncSelection();
        }

        // ---------------- navigation tree ----------------
        private void BuildTree()
        {
            _syncing = true;
            NavTree.Items.Clear();
            foreach (var node in Nav.Tree())
            {
                NavTree.Items.Add(BuildItem(node));
            }
            _syncing = false;
        }

        private static TreeViewItem BuildItem(NavNode node)
        {
            var item = new TreeViewItem
            {
                Header = node.Label,
                Tag = node,
                IsExpanded = node.Children.Count > 0,
                IsEnabled = node.Enabled,
                Margin = new Thickness(0, 1, 0, 1)
            };
            if (!node.Enabled) item.ToolTip = Localization.Lang.Pick("旧工程里此入口无内容", "No content at this entry in the legacy project");
            foreach (var child in node.Children)
            {
                item.Items.Add(BuildItem(child));
            }
            return item;
        }

        private void TreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (_syncing) return;
            if (e.NewValue is not TreeViewItem item || item.Tag is not NavNode node) return;
            if (string.IsNullOrEmpty(node.View)) return;
            Nav.Go(null, node.View, node.Query);
        }

        private void SyncSelection()
        {
            _syncing = true;
            try
            {
                var match = FindNode(NavTree, Nav.CurrentView, Nav.CurrentQuery);
                if (match != null)
                {
                    match.IsSelected = true;
                    ExpandParents(match);
                }
            }
            finally
            {
                _syncing = false;
            }
        }

        private static TreeViewItem? FindNode(ItemsControl parent, string view, string query)
        {
            foreach (var obj in parent.Items)
            {
                if (obj is not TreeViewItem item) continue;
                if (item.Tag is NavNode node && node.View == view && node.Query == query) return item;
                var hit = FindNode(item, view, query);
                if (hit != null) return hit;
            }
            return null;
        }

        private void ExpandParents(TreeViewItem item)
        {
            var parent = ItemsControl.ItemsControlFromItemContainer(item) as TreeViewItem;
            while (parent != null)
            {
                parent.IsExpanded = true;
                parent = ItemsControl.ItemsControlFromItemContainer(parent) as TreeViewItem;
            }
        }

        private void FrameNavigated(object sender, NavigationEventArgs e)
        {
            if (e.Content is DependencyObject root) Lang.Apply(root);
            if (e.Content is ILangRefresh p) p.RefreshLang();
            UpdateCrumb();
            SyncSelection();
        }

        /// <summary>
        /// 切换语言后补刷“代码/绑定生成”的文本：左菜单与面包屑由 UpdateChrome 处理，
        /// 这里负责当前页和 ViewModel 里的动态文字（曲线底部统计、-- 无数据、模式回读等）。
        /// </summary>
        private void RefreshLangTexts()
        {
            if (ContentFrame?.Content is DependencyObject root) Lang.Apply(root);
            if (DataContext is MainViewModel vm) vm.RefreshLang();
            if (ContentFrame?.Content is ILangRefresh page) page.RefreshLang();
        }

        public void ShowMessage(string message)
        {
            _message = message;
            StatusMsg.Text = message;
            _msgTimer.Stop();
            _msgTimer.Start();
        }

        // ---------------- top bar handlers ----------------
        private void LangChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LangBox.SelectedItem is not ComboBoxItem item) return;
            var tag = item.Tag as string;
            Lang.Set(tag == "En" ? UiLang.En : UiLang.Zh);
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            if (ContentFrame.CanGoBack) ContentFrame.GoBack();
            else Nav.Go(null, "PageStatus");
        }

        private void BtnLightTheme(object sender, RoutedEventArgs e) => ThemeHelper.ApplyTheme("Light");
        private void BtnDarkTheme(object sender, RoutedEventArgs e) => ThemeHelper.ApplyTheme("Dark");

        /// <summary>
        /// 窗口句柄刚建好时把系统标题栏染成当前主题色（启动时 App 里那次 ApplyTheme 早于本窗口）。
        /// </summary>
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            AeroFuelDetect.Themes.TitleBarTheme.Apply(this, ThemeHelper.Current == "Dark");
        }

        /// <summary>
        /// 关窗不再"静默卡住"。Core_Stop 会等设备线程、采集线程、流程线程和报告子进程
        /// 收尾（报告最长可到 300 s），期间弹一个模态小窗：模态窗开着，主界面就一个字
        /// 都点不了，比逐个控件 disable 简单也可靠。收尾完成自动关掉模态窗再退出主窗。
        /// 注意：--smoke 是无人值守的自动化跑批，不能弹对话框。
        /// </summary>
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (_closeConfirmed || _smokeMode || !CoreBridge.Started)
            {
                base.OnClosing(e);
                return;
            }

            e.Cancel = true;

            var dlg = new Window
            {
                Title = Localization.Lang.IsEnglish ? "Closing" : "正在关闭",
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.SingleBorderWindow,
                ShowInTaskbar = false,
                // 固定尺寸：SizeToContent 在非 100% 系统缩放下会把外框算得远大于内容，
                // 弹出时横着拉出屏幕。这里直接给宽高，字号/换行都在 420×176 内放得下。
                Width = 420,
                Height = 176,
            };
            // 背景跟着主题令牌走（不能用 SystemColors.WindowBrush：深色主题下会闪一块白）。
            dlg.SetResourceReference(Window.BackgroundProperty, "Window.Background.Brush");

            var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 16) };
            var msg = new TextBlock
            {
                Text = Localization.Lang.IsEnglish ? "Closing: waiting for the device thread, acquisition thread and report finalization…" : "正在关闭：等待设备线程、采集线程与报告收尾…",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 340,
            };
            // 文字色也走令牌，深色主题下不会出现黑字压深底。
            msg.SetResourceReference(TextBlock.ForegroundProperty, "Primary.Text.Brush");
            panel.Children.Add(msg);
            panel.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 6,
                Margin = new Thickness(0, 16, 0, 16),
            });
            var force = new Button
            {
                Content = Localization.Lang.IsEnglish ? "Force exit (the report may be incomplete)" : "强制退出（报告可能不完整）",
                HorizontalAlignment = HorizontalAlignment.Right,
                Padding = new Thickness(10, 4, 10, 4),
            };
            force.Click += (_, __) => Environment.Exit(0);
            panel.Children.Add(force);
            dlg.Content = panel;

            // 模态窗不给点 X：关不关只由收尾结果决定。
            bool allowClose = false;
            dlg.Closing += (_, ev) => { if (!allowClose) ev.Cancel = true; };

            Task.Run(() => CoreBridge.Stop()).ContinueWith(_ =>
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // 收尾可能在对话框显示之前就结束：那时候先挂到 Loaded 上，别去 Close 一个没显示过的窗。
                    if (dlg.IsLoaded) { allowClose = true; dlg.Close(); }
                    else dlg.Loaded += (_, __) => { allowClose = true; dlg.Close(); };
                })));

            dlg.ShowDialog();

            // 这里不能直接 Close()：此刻还在 WmClose 到 OnClosing 的调用栈里，
            // 再调 Close 会命中 Window.VerifyNotClosing，抛「在窗口关闭期间…」并闪退。
            // 把确认关窗的动作排到当前消息处理之后，由外层消息循环再收一次。
            _closeConfirmed = true;
            Dispatcher.BeginInvoke(new Action(() => Close()), DispatcherPriority.Normal);
        }

        protected override void OnClosed(EventArgs e)
        {
            _pollTimer.Stop();
            _msgTimer.Stop();
            CoreBridge.Stop();
            base.OnClosed(e);
        }
    }
}

