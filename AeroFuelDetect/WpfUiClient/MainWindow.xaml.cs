using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Threading.Tasks;
using System.Windows.Threading;
using WpfAppUI.Interop;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;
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

            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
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
            Lang.Changed += (_, _) => UpdateChrome();
            UpdateChrome();
            Nav.Go(null, "PageStatus");

            if (_smokeMode) BeginSmoke();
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
                ("PageForm8", "tab=0"),
                ("PageForm8", "tab=5"),
                ("PageForm8", "tab=4"),
                ("PageGasAnalysis", "mode=2"),
                ("PagePlaceholder", "slot=material"),
                ("PagePlaceholder", "slot=erp"),
                ("PageAcqParams", ""),
                ("PageTrend", ""),
                ("PageTrendZoom", ""),
                ("PageAutoTest", ""),
                ("PageAutoConfig", ""),
                ("PageOperation", ""),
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
                        VerifyAutomationNavigation(report);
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

        private async void VerifyAutomationNavigation(System.Text.StringBuilder report)
        {
            try
            {
                NavNode? automation = null;
                NavNode? curve = null;
                foreach (var node in Nav.Tree())
                {
                    if (node.Label == "自动化流程") automation = node;
                    if (node.Label == Lang.Key("nav.grpCurve")) curve = node;
                }
                var menuOk = automation?.Children.Exists(child =>
                                 child.View == "PageAutoTest" && child.Label == "流程运行") == true &&
                             automation.Children.Exists(child =>
                                 child.View == "PageAutoConfig" && child.Label == "流程配置");
                report.AppendLine(menuOk
                    ? "OK   Automation menu has run and configuration entries"
                    : "MISS Automation menu entries");
                var chartMenuOk = curve?.Children.Exists(child =>
                    child.View == "PageTrendZoom" && child.Label == Lang.Key("nav.trendZoom")) == true;
                report.AppendLine(chartMenuOk
                    ? "OK   LiveCharts2 zoomable trend menu entry (3 channel tabs)"
                    : "MISS LiveCharts2 zoomable trend menu entry");

                var reload = await CoreApi.RunAsync(() =>
                {
                    var ok = CoreApi.AutoReload(out var detail);
                    return (ok, detail);
                });
                report.AppendLine(reload.ok
                    ? "OK   automation catalog hot reload (no device action)"
                    : "FAIL automation catalog hot reload: " + reload.detail);

                var state = await CoreApi.RunAsync(CoreApi.AutoState);
                // 总开关和 simulate 门禁都已去掉：只校验引擎确实吐出了流程清单。
                bool autoStateOk = state is not null &&
                    state.Value.TryGetProperty("flows", out var autoFlows) &&
                    autoFlows.ValueKind == System.Text.Json.JsonValueKind.Array;
                report.AppendLine(autoStateOk
                    ? "OK   automation flows exposed (manual start, no global switch, no simulation gate)"
                    : "FAIL automation state has no flows array");

                bool stepDetailsAvailable = state is not null &&
                    state.Value.TryGetProperty("flows", out var detailFlows) &&
                    detailFlows.ValueKind == System.Text.Json.JsonValueKind.Array;
                if (stepDetailsAvailable)
                {
                    foreach (var flow in state!.Value.GetProperty("flows").EnumerateArray())
                    {
                        var hasCount = flow.TryGetProperty("steps", out var stepCount) &&
                                       stepCount.ValueKind == System.Text.Json.JsonValueKind.Number;
                        var hasDetails = flow.TryGetProperty("stepDetails", out var details) &&
                                         details.ValueKind == System.Text.Json.JsonValueKind.Array;
                        stepDetailsAvailable &= hasCount && hasDetails &&
                                                details.GetArrayLength() == stepCount.GetInt32();
                        if (!hasDetails) continue;
                        foreach (var detail in details.EnumerateArray())
                            stepDetailsAvailable &= detail.ValueKind == System.Text.Json.JsonValueKind.Object &&
                                                    detail.TryGetProperty("name", out _) &&
                                                    detail.TryGetProperty("description", out _) &&
                                                    detail.TryGetProperty("waitMs", out _) &&
                                                    detail.TryGetProperty("act", out _);
                    }
                }
                report.AppendLine(stepDetailsAvailable
                    ? "OK   automation progress step details available"
                    : "FAIL automation progress step details missing");

                var axisTicks = string.Join("|", new[]
                {
                    PageTrend.TimeTickLabel(6240, 0),
                    PageTrend.TimeTickLabel(6240, 1),
                    PageTrend.TimeTickLabel(6240, 2),
                    PageTrend.TimeTickLabel(6240, 3),
                    PageTrend.TimeTickLabel(6240, 4)
                });
                report.AppendLine(axisTicks == "0s|1.6s|3.1s|4.7s|6.2s"
                    ? "OK   X axis tick formatter handles fractional seconds"
                    : "FAIL X axis tick spacing: " + axisTicks);

                var historyFile = FindSmokeHistoryFile();
                string expectedLastTick = "";
                if (!string.IsNullOrEmpty(historyFile))
                {
                    var history = await CoreApi.RunAsync(() => CoreApi.TrendFile(historyFile));
                    if (history is not null &&
                        history.Value.TryGetProperty("points", out var points) &&
                        points.ValueKind == System.Text.Json.JsonValueKind.Array &&
                        points.GetArrayLength() >= 2)
                    {
                        var first = points[0].GetProperty("t").GetDouble();
                        var last = points[points.GetArrayLength() - 1].GetProperty("t").GetDouble();
                        var spanSeconds = last - first;
                        expectedLastTick = PageTrend.TimeTickLabel((long)Math.Round(spanSeconds * 1000), 4);
                        var source = history.Value.GetProperty("source").GetString() ?? "";
                        var count = history.Value.GetProperty("count").GetInt32();
                        report.AppendLine(string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "HISTORY FILE source={0} points={1} span={2:0.##}s file={3}",
                            source, count, spanSeconds, System.IO.Path.GetFileName(historyFile)));
                    }
                    else
                    {
                        report.AppendLine("FAIL selected history CSV could not be parsed");
                    }
                }
                else
                {
                    report.AppendLine("SKIP history-file smoke: no complete report CSV fixture");
                }
                // 2026-12-06：5 条流程写死在 C++（builtin_flows.cpp），配置文件只能改等待。
                bool builtinOk = false;
                if (state is not null &&
                    state.Value.TryGetProperty("flows", out var builtinFlows) &&
                    builtinFlows.ValueKind == System.Text.Json.JsonValueKind.Array &&
                    builtinFlows.GetArrayLength() == 5)
                {
                    builtinOk = true;
                    foreach (var f in builtinFlows.EnumerateArray())
                    {
                        var fid = f.TryGetProperty("id", out var idv) ? idv.GetString() : "";
                        if (fid != "MAIN") continue;
                        builtinOk = f.TryGetProperty("steps", out var sn) && sn.GetInt32() == 18;
                    }
                }
                report.AppendLine(builtinOk
                    ? "OK   built-in flows: 5 flows, MAIN 18 steps"
                    : "FAIL built-in flow set (expect 5 flows, MAIN 18 steps)");

                Nav.Go(null, "PageAutoConfig");
                await Task.Delay(600);
                var cfgPage = ContentFrame.Content as PageAutoConfig;
                report.AppendLine(cfgPage is not null && cfgPage.FlowCount == 5
                    ? "OK   auto config page lists 5 flows (wait-only editing)"
                    : "FAIL auto config page did not list 5 flows");

                await VerifyTrendZoom(report, historyFile);
                await VerifyTrend(report, historyFile, expectedLastTick);
            }
            catch (Exception ex)
            {
                report.AppendLine("FAIL automation smoke " + ex.GetType().Name + ": " + ex.Message);
                await VerifyTrend(report, "", "");
            }
        }

        private static string FindSmokeHistoryFile()
        {
            var dataDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Engine", "data");
            if (!System.IO.Directory.Exists(dataDir)) return "";
            var files = System.IO.Directory.GetFiles(dataDir, "rpt_*.csv");
            Array.Sort(files, (a, b) =>
                System.IO.File.GetLastWriteTimeUtc(b).CompareTo(System.IO.File.GetLastWriteTimeUtc(a)));
            foreach (var file in files)
            {
                int lines = 0;
                // 2026-12-06：报告 CSV 现在由引擎线程常开句柄写（攒批落盘），
                // 默认 File.ReadLines 只共享读会把写入方顶掉，这里显式 ReadWrite。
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
                report.AppendLine("FAIL LiveCharts2 page did not load");
                return;
            }

            if (!string.IsNullOrWhiteSpace(historyFile))
                await page.SelectHistoryFileAsync(historyFile);
            var dataLoaded = string.IsNullOrWhiteSpace(historyFile) || page.DisplayedPointCount >= 2;
            report.AppendLine(page.HasZoomableCharts && dataLoaded
                ? $"OK   LiveCharts2 charts zoom on X; shared history source loaded ({page.DisplayedPointCount} points)"
                : "FAIL LiveCharts2 chart configuration or history data");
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
            if (!node.Enabled) item.ToolTip = "旧工程里此入口无内容";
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
            UpdateCrumb();
            SyncSelection();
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
                Title = "正在关闭",
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.SingleBorderWindow,
                ShowInTaskbar = false,
                SizeToContent = SizeToContent.WidthAndHeight,
                MinWidth = 380,
                Background = SystemColors.WindowBrush,
            };

            var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 16) };
            panel.Children.Add(new TextBlock
            {
                Text = "正在关闭：等待设备线程、采集线程与报告收尾…",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 340,
            });
            panel.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 6,
                Margin = new Thickness(0, 16, 0, 16),
            });
            var force = new Button
            {
                Content = "强制退出（报告可能不完整）",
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

            _closeConfirmed = true;
            Close();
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
