// =============================================================================
// 主窗口（窗口层，只做四件事）
//   1. 装配：服务容器（AppHost）、主题接管（WindowChromeFix）、外壳（AppShell.Init）；
//   2. 一个 300 ms 的采样泵（CoreBridge.PullAsync）；
//   3. 关窗收尾（ShutdownCoordinator）；
//   4. --smoke 无人值守自检。
//
// 顶栏、面包屑、导航树、状态栏提示、标题栏三个按钮都在 Shell\AppShell 里；
// 页面建/缓存/切换在 Navigation\Nav；外观文字在 Shell\ChromeController。
// 这里不再出现任何页面、绑定路径或导航分支。
// =============================================================================
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfAppUI.Diagnostics;
using WpfAppUI.Services;
using WpfAppUI.Shell;
using WpfAppUI.ViewModels;

namespace WpfAppUI
{
    public partial class MainWindow : Window
    {
        private readonly DispatcherTimer _pollTimer;
        private readonly bool _smokeMode;
        private readonly bool _benchMode;
        private readonly ShutdownCoordinator _shutdown = new();
        private bool _closing;      // 关窗后不再重启采样定时器

        public MainWindow()
        {
            InitializeComponent();

            // 自绘标题栏必备：最大化按显示器工作区修正（Win10 没有 8px 溢出）、右键标题栏弹系统菜单。
            Hmi.Themes.WindowChromeFix.Attach(this);

            _smokeMode = Environment.GetCommandLineArgs().Contains("--smoke");
            _benchMode = Environment.GetCommandLineArgs().Contains("--bench");

            // 窗口自己的 VM 只装状态栏那两块；页面各自建自己的 DataContext。
            DataContext = new ViewModels.Pages.MainWindowVm(AppHost.Current.Status, AppHost.Current.Watch);

            AppHost.Current.Nav.Attach(this);
            Shell.Init(this);           // 建导航树/外观控制器，并打开首页

            AppHost.Current.Status.AppendLog("WPF 客户端启动");
            Loaded += async (_, _) =>
            {
                await AppHost.Current.Bridge.StartAsync();
            };

            // 采集快照“取完再定时”：不再按固定 300 ms 硬节拍，避免某一次拉取超过 300 ms
            // 时整拍被 _pulling 丢掉。Tick 里先停表、拉完再补足 300 ms 的差额重启。
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _pollTimer.Tick += async (_, _) =>
            {
                _pollTimer.Stop();      // 先停：await 期间不可能重入
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await AppHost.Current.Bridge.PullAsync();
                    AppHost.Current.Bridge.DrainToUi();
                }
                finally
                {
                    sw.Stop();
                    var rest = 300 - (int)sw.ElapsedMilliseconds;
                    _pollTimer.Interval = TimeSpan.FromMilliseconds(rest > 30 ? rest : 30);
                    if (!_closing) _pollTimer.Start();
                }
            };
            _pollTimer.Start();

            if (_smokeMode) new SmokeRunner(ContentFrame, Crumb).Begin();
            else if (_benchMode) new BenchRunner(ContentFrame).Begin();
        }

        // ---------------- 对外转发给外壳（Nav / SmokeRunner / 页面提示用） ----------------
        public Frame ContentFrame => Shell.PageHost;

        public TextBlock Crumb => Shell.CrumbBlock;

        /// <summary>Called by Nav before the frame swaps its content.</summary>
        public void ReflectNavigation() => Shell.Reflect();

        public void ShowMessage(string message) => Shell.ShowMessage(message);

        /// <summary>
        /// 关窗不再"静默卡住"：收尾交给 ShutdownCoordinator 弹模态小窗，
        /// 这里只做判定（--smoke 不弹窗）并在收尾结束后把关闭动作排到消息循环再收一次。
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
            _closing = true;
            _pollTimer.Stop();
            AppHost.Current.Bridge.Stop();
            base.OnClosed(e);
        }
    }
}
