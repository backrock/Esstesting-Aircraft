using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfAppUI.Navigation;
using WpfAppUI.Model;

namespace WpfAppUI.Pages
{
    /// <summary>
    /// 工作台（原型 dashboard）：当前试验 / 最近报告 / 设备健康 三张卡。
    /// 页面只做只读呈现，不写任何运行状态；报告列表按目录扫描，进页面刷一次、之后 10 秒补刷。
    /// </summary>
    public partial class PageDashboard : Page
    {
        private readonly DashboardPageState _vm;
        private readonly DispatcherTimer _timer;

        public PageDashboard()
        {
            InitializeComponent();
            _vm = new DashboardPageState(AppHost.Current.Live, AppHost.Current.Status, AppHost.Current.Cond,
                                         AppHost.Current.Runs, AppHost.Current.Engine);
            DataContext = _vm;
            RecentHost.ItemsSource = _vm.Recent;
            HealthHost.ItemsSource = _vm.Health;

            // 报告是新文件落盘才有的，进去先刷，之后每 10 秒补一次（没有新报告不会动界面）。
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _timer.Tick += (s, e) => Refill();
            Loaded += (s, e) =>
            {
                Refill();
                _vm.Refresh();
                _timer.Start();
                // 最近报告那张卡的行是 DataTemplate 现生成的，模板不理 Lang.Apply 自己那份缓存，
                // 切语言后必须把当前这棵树再扫一遍，否则“查看”这类按钮还会是中文。
                Localization.Lang.Changed += OnLangChanged;
            };
            Unloaded += (s, e) => { _timer.Stop(); Localization.Lang.Changed -= OnLangChanged; };
        }

        private void OnLangChanged(object? s, EventArgs e) => Localization.Lang.Apply(this);

        /// <summary>最近报告表每行的“查看”按钮：模板实例化时按当前语言取词，切语言后重建的行也不会残留中文。</summary>
        private void OnViewBtnLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button button)
                button.Content = Localization.Lang.Translate("查看");
        }

        private void Refill()
        {
            _vm.Refresh();
            NoReportHint.Visibility = _vm.Recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 打开当前试验：校准流程在跑就进它自己的校准页；样品试验进行中进运行页；
        /// 未开始的草稿进信息页（只是填表，不碰引擎）。都带上实例编号 / 项目号。
        /// </summary>
        private void GoRun(object s, RoutedEventArgs e)
        {
            // 校准不建试验实例，目标页只能从引擎当前流程号推：TEMP → 热电偶校准页，HEAT → 热流校准页。
            var runningFlowId = AppHost.Current.Engine.RunningFlowId;
            if (runningFlowId == "TEMP")
            {
                AppHost.Current.Nav.Go(this, "PageTempCal", "item=hose2");
                return;
            }
            if (runningFlowId == "HEAT")
            {
                AppHost.Current.Nav.Go(this, "PageHeatCal", "item=hose2");
                return;
            }

            var run = AppHost.Current.Runs.Current;
            if (run is null)
            {
                AppHost.Current.Nav.Go(this, "PageSampleRun", "item=hose2");
                return;
            }
            var target = run.State == Model.RunState.Running ? "PageSampleRun" : "PageBasicInfo";
            AppHost.Current.Nav.Go(this, target, "item=hose2&run=" + run.RunId);
        }

        /// <summary>空态/无实例时的「新建试验」。</summary>
        private void GoNew(object s, RoutedEventArgs e)
            => AppHost.Current.Nav.Go(this, "PageNewTest");

        /// <summary>最近报告卡的「全部 →」：进报告列表页（按报告文件一行一条），不是试验列表。</summary>
        private void GoReportList(object s, RoutedEventArgs e)
            => AppHost.Current.Nav.Go(this, "PageReportList");

        /// <summary>查看：直接打开这份报告 xlsx（结果页的做法一致，不在页内再画一遍报告）。</summary>
        private void OpenReport(object s, RoutedEventArgs e)
        {
            if (!(s is FrameworkElement el) || !(el.DataContext is RecentReport r) || string.IsNullOrEmpty(r.Path)) return;
            try
            {
                Process.Start(new ProcessStartInfo(r.Path) { UseShellExecute = true });
                AppHost.Current.Status.AppendLog("已打开报告：" + r.Path);
            }
            catch (Exception ex)
            {
                AppHost.Current.Nav.Host?.ShowMessage("打开报告失败：" + ex.Message);
            }
        }

        /// <summary>刷新健康行：只重扫报告与在线状态，不动别的。</summary>
        private void RefreshHealth(object s, RoutedEventArgs e)
        {
            _vm.Refresh();
            AppHost.Current.Status.AppendLog("已刷新工作台报告与设备状态");
        }
    }
}
