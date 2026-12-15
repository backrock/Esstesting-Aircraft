// =============================================================================
// 主窗口（只做“装配 + 事件转发”，不再承载业务）
//
// 窗口骨架本身只剩四件事：
//   1. 构造函数里装配：服务容器（AppHost）、导航树控制器、外壳外观控制器、
//      自检器（--smoke 时启动）、引擎的“继续热流校准/回原点”订阅；
//   2. 一个 300 ms 的采样泵（CoreBridge.PullAsync）；
//   3. XAML 事件 → 控制器的一行转发；
//   4. 窗口生命周期（标题栏主题、关窗收尾、关闭时停泵）。
//
// 各类逻辑现在都在自己的类里：
//   Shell\NavTreeController     左侧导航树（建树/高亮/展开/选中回调）
//   Shell\ChromeController      顶栏文字、面包屑、状态栏提示、语言框、主题按钮、返回
//   Shell\ShutdownCoordinator   关窗时的“正在关闭”模态窗与收尾
//   Views\Dialogs\CalChoiceDialog  热电偶段烧完的二选一对话框
//   Diagnostics\SmokeRunner     --smoke 无人值守自检
// =============================================================================
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Windows.Threading;
using WpfAppUI.Diagnostics;
using WpfAppUI.Localization;
using WpfAppUI.Shell;
using WpfAppUI.ViewModels;
using WpfAppUI.Views.Dialogs;

namespace WpfAppUI
{
    /// <summary>
    /// Application shell: owns the frame, the sampling pump and the window lifetime.
    /// Page/nav/chrome/dialog logic lives in the controllers listed above.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly DispatcherTimer _pollTimer;
        private readonly bool _smokeMode;
        private readonly NavTreeController _navTree;
        private readonly ChromeController _chrome;
        private readonly ShutdownCoordinator _shutdown = new();
        private bool _calChoiceOpen;
        private bool _closing;      // 关窗后不再重启采样定时器

        public MainWindow()
        {
            InitializeComponent();

            // 自绘标题栏必备：最大化按显示器工作区修正（Win10 没有 8px 溢出）、右键标题栏弹系统菜单。
            // 不调这一句，最大化在 Win10 上会顶出屏幕一圈、标题栏被裁掉一条。
            Hmi.Themes.WindowChromeFix.Attach(this);

            _smokeMode = Environment.GetCommandLineArgs().Contains("--smoke");
            // 窗口自己的 VM 只装状态栏那两块；页面各自建自己的 DataContext，不再从这里取。
            DataContext = new ViewModels.Pages.MainWindowVm(AppHost.Current.Status, AppHost.Current.Watch);

            AppHost.Current.Nav.Attach(this);
            ContentFrame.Navigated += FrameNavigated;

            AppHost.Current.Status.AppendLog("WPF 客户端启动");
            Loaded += async (_, _) =>
            {
                await AppHost.Current.Bridge.StartAsync();
            };

            // 采集快照“取完再定时”：不再按固定 300 ms 硬节拍，避免某一次拉取超过 300 ms
            // 时整拍被 _pulling 丢掉。Tick 里先停表、拉完再补足 300 ms 的差额重启。
            // 表格行不靠定时器：流程线程按帧时间戳攒满 1 秒结算一行放进队列，这里只取走。
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _pollTimer.Tick += async (_, _) =>
            {
                _pollTimer.Stop();      // 先停：await 期间不可能重入，那一拍不会被吞
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await AppHost.Current.Bridge.PullAsync();
                    AppHost.Current.Bridge.DrainToUi();   // 流程线程结算好的行/均值/备注，只在这里插行赋值
                }
                finally
                {
                    sw.Stop();
                    // 拉取耗时从下一个周期里扣掉，正常时仍约 300 ms 一次；
                    // 拉取本身超过 300 ms 就立刻再拉（下限 30 ms，避免空转）。
                    var rest = 300 - (int)sw.ElapsedMilliseconds;
                    _pollTimer.Interval = TimeSpan.FromMilliseconds(rest > 30 ? rest : 30);
                    if (!_closing) _pollTimer.Start();
                }
            };
            _pollTimer.Start();

            _navTree = new NavTreeController(NavTree);
            _chrome = new ChromeController(this, BrandSub, MenuTitle, LangLabel, BtnLight, BtnDark,
                                           BtnBack, StatusMsg, Crumb, _navTree);

            LangBox.SelectedIndex = 0;
            Lang.Changed += (_, _) =>
            {
                _chrome.Update();
                _chrome.RefreshLangTexts(ContentFrame);
            };
            _chrome.Update();
            // 校准流程「继续热流校准 / 回原点」的选择弹窗只在这里订阅一次。
            // 页面由 Nav 缓存、不再每次导航新建，但订阅仍挂在窗口上：一次生命周期只挂一次。
            AppHost.Current.Engine.ChoiceRequested += OnCalChoiceRequested;
            AppHost.Current.Nav.Go(null, "PageStatus");

            if (_smokeMode) new SmokeRunner(ContentFrame, LangBox, Crumb).Begin();
        }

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
                var dlg = new CalChoiceDialog(this, Icon);
                dlg.ShowDialog();

                if (dlg.ContinueHeat)
                {
                    if (!AppHost.Current.Engine.ChooseContinueHeat())
                        AppHost.Current.Status.AppendLog("选择继续热流校准失败：流程已不在等待选择状态。");
                }
                else
                {
                    if (!AppHost.Current.Engine.ChooseOrigin())
                        AppHost.Current.Status.AppendLog("选择回原点失败：流程已不在等待选择状态。");
                }
            }
            finally
            {
                _calChoiceOpen = false;
            }
        }

        // ---------------- XAML 事件转发 ----------------
        private void TreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
            => _navTree.OnSelected(e.NewValue);

        private void LangChanged(object sender, SelectionChangedEventArgs e)
            => _chrome.OnLanguageChanged(LangBox.SelectedItem as ComboBoxItem);

        private void BtnBack_Click(object sender, RoutedEventArgs e) => _chrome.GoBack(ContentFrame);

        private void BtnLightTheme(object sender, RoutedEventArgs e) => AppHost.Current.Theme.ApplyTheme("Light");
        private void BtnDarkTheme(object sender, RoutedEventArgs e) => AppHost.Current.Theme.ApplyTheme("Dark");

        private void FrameNavigated(object sender, NavigationEventArgs e)
        {
            if (e.Content is DependencyObject root) Lang.Apply(root);
            if (e.Content is ILangRefresh p) p.RefreshLang();
            _chrome.UpdateCrumb();
            _navTree.SyncSelection();
        }

        /// <summary>Called by Nav before the frame swaps its content, so the
        /// breadcrumb and the tree highlight never lag one page behind.</summary>
        public void ReflectNavigation()
        {
            _chrome.UpdateCrumb();
            _navTree.SyncSelection();
        }

        public void ShowMessage(string message) => _chrome.ShowMessage(message);

        // ---------------- 自绘标题栏 ----------------
        // 窗口 WindowStyle=None，非客户区不再存在，标题栏这条 44 高的顶栏就是命中区，
        // 拖拽/双击最大化由 WindowChrome 提供，这里只接三个按钮。
        private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void BtnMax_Click(object sender, RoutedEventArgs e)
            => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        /// <summary>最大化时按钮图标换成“双框”，提示文字跟着变。</summary>
        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);

            // 构造期 InitializeComponent 里就可能触发，字段可能还没赋值。
            if (GlyphMax is null || GlyphRestore is null) return;

            var maximized = WindowState == WindowState.Maximized;
            GlyphMax.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
            GlyphRestore.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
            BtnMax.ToolTip = maximized ? "还原" : "最大化";
        }

        /// <summary>
        /// 关窗不再"静默卡住"：收尾交给 ShutdownCoordinator 弹模态小窗，
        /// 这里只做判定（--smoke 不弹窗）并在收尾结束后把关闭动作排到消息循环再收一次。
        /// 这里不能直接 Close()：此刻还在 WmClose 到 OnClosing 的调用栈里，
        /// 再调 Close 会命中 Window.VerifyNotClosing，抛「在窗口关闭期间…」并闪退。
        /// </summary>
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (_shutdown.Confirmed || _smokeMode || AppHost.Current.Bridge.Started != true)
            {
                base.OnClosing(e);
                return;
            }

            e.Cancel = true;
            _shutdown.ShowWaitingWindow(this, AppHost.Current.Bridge, () =>
            {
                _shutdown.Confirmed = true;
                Dispatcher.BeginInvoke(new Action(() => Close()), DispatcherPriority.Normal);
            });
        }

        protected override void OnClosed(EventArgs e)
        {
            _closing = true;        // 先置位：正在 await 的 Tick 收尾时不会再 Start
            _pollTimer.Stop();
            AppHost.Current.Bridge.Stop();
            base.OnClosed(e);
        }
    }
}
