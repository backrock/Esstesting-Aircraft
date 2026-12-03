using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Windows.Threading;
using WpfAppUI.Interop;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;
using WpfAppUI.ViewModels;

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

        public MainWindow()
        {
            InitializeComponent();

            Nav.Attach(this);
            ContentFrame.Navigated += FrameNavigated;

            if (DataContext is MainViewModel vm)
            {
                vm.AppendLog("WPF 客户端启动");
                CoreBridge.Start(vm);
            }

            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _pollTimer.Tick += (_, _) =>
            {
                if (DataContext is MainViewModel v) CoreBridge.Pull(v);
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

            if (Environment.GetCommandLineArgs().Contains("--smoke")) BeginSmoke();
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
                ("PageAutoTest", ""),
                ("PageOperation", ""),
                ("PageAForm4", "")
            };

            var report = new System.Text.StringBuilder();
            int i = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            timer.Tick += (_, _) =>
            {
                try
                {
                    if (i >= steps.Length)
                    {
                        timer.Stop();
                        VerifyTrend(report);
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

                    var step = steps[i];
                    Nav.Go(null, step.View, step.Query);
                    var shown = ContentFrame.Content?.GetType().Name ?? "null";
                    report.AppendLine($"{(shown == step.View ? "OK  " : "MISS")} {step.View} {step.Query} -> {shown} | {Crumb.Text}");
                    if (i is 9 or 11 or 12)
                    {
                        report.AppendLine("    " + Lang.Current + " texts: " + SampleTexts(ContentFrame.Content as DependencyObject));
                    }
                }
                catch (Exception ex)
                {
                    report.AppendLine("FAIL " + ex.GetType().Name + ": " + ex.Message);
                }
                i++;
            };
            timer.Start();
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
        private void VerifyTrend(System.Text.StringBuilder report)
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
                        foreach (var child in LogicalTreeHelper.GetChildren(node))
                            if (child is DependencyObject d) Walk(d);
                    }
                    Walk(page);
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
            t.Tick += (_, _) =>
            {
                t.Stop();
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
                Margin = new Thickness(0, 1, 0, 1)
            };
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

        protected override void OnClosed(EventArgs e)
        {
            _pollTimer.Stop();
            _msgTimer.Stop();
            CoreBridge.Stop();
            base.OnClosed(e);
        }
    }
}
