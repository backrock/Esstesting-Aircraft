using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WpfAppUI.Controls.Ui;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;
using WpfAppUI.ViewModels.Pages;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 样品测试（旧 Form1D）：一条 MAIN 流程、一张 SampleRows 表、sample 报告口径。
    /// 页面壳子（按钮/回原点/开始试验/边界条件/贴底）都在 FlowTestPageBase；本页只声明自己的差异。
    ///
    /// 2026-12-23 界面改版（只改这一页当样板）：
    ///   - 采集表去掉，换成“阶段看板”：一个阶段只显示这一阶段自己的曲线 + 当前值；
    ///   - 供气 / 点火 / 喷油 六个按钮并成三个：按钮文字就是回读状态，点一下切到相反状态；
    ///   - 数据照旧：表格控件没了，SampleRows / RawRows 仍在后台累积，导出与报告完全不受影响。
    /// </summary>
    public partial class PageSampleRun : FlowTestPageBase
    {
        protected override string FlowId => "MAIN";
        protected override string ViewMode => "sample";
        protected override string SelfName => "样品测试";
        protected override string OtherName => "热电偶校准";
        protected override string StartHint =>
            "到位后开始按秒记录数据；结束（回原点 / 关火）后自动导出数据表 + 检测报告。";

        protected override TextBlock ConditionsText => CondResult;
        // 本页已没有“保存流程时长”按钮（保存入口在基本信息页），气泡随之停用。
        protected override System.Windows.Controls.Primitives.Popup? ConditionsToast => null;
        protected override ObservableCollection<SampleRow> RowsOf(FlowPageVm page) => page.Flows.SampleRows;

        /// <summary>阶段看板：本页自己的，1 秒按流程快照换段、按每秒整行喂曲线。</summary>
        private readonly StageBoardViewModel _stage = new();

        private readonly DispatcherTimer _ui = new() { Interval = TimeSpan.FromSeconds(1) };

        /// <summary>页头卡接线器 + 本页所属试验类型（页签跳转要带上 item）。</summary>
        private ExpHeadBinder? _expHead;
        private string _expItem = "hose";

        /// <summary>页面内容最小高度（小于这个数就滚动）：页头 + 胶囊 + 输出控制 + 读数 + 曲线最小高之和的下限。</summary>
        private const double MinContentHeight = 520;

        /// <summary>把主 Grid 的最小高度对齐到视口（减 20,20 外边距），窗口矮时不挤压、改滚动。</summary>
        private void FitViewport()
        {
            if (MainGrid == null || RunScroll == null) return;
            var vh = RunScroll.ViewportHeight;
            if (double.IsNaN(vh) || vh <= 0) return;
            var want = Math.Max(MinContentHeight, vh - 40);
            if (Math.Abs(MainGrid.MinHeight - want) > 0.5) MainGrid.MinHeight = want;
        }

        public PageSampleRun()
        {
            InitializeComponent();
            // 本页只持自己的页面 VM（引用五个窄模型），不再有外壳 VM。
            DataContext = new FlowPageVm(AppHost.Current.Live, AppHost.Current.AvgMain, AppHost.Current.TopMain,
                                              AppHost.Current.Cond, AppHost.Current.Flows, AppHost.Current.Status)
            {
                Stage = _stage
            };
            HookPageLifecycle();

            // 小窗口适配（用户 2026-12-24）：Grid 至少占满视口，"*" 行照常铺满；
            // 窗口小于内容最小需求时由 ScrollViewer 出滚动条，不裁曲线和按钮。
            RunScroll.SizeChanged += (_, _) => FitViewport();
            Loaded += (_, _) =>
            {
                FitViewport();
                AppHost.Current.Bridge.RowTap = OnRowOfMain;
                RefreshOutputs();
                Tick(null, EventArgs.Empty);
                _ui.Start();

                var it = AppHost.Current.Nav.Get("item");
                _expItem = string.IsNullOrEmpty(it) ? "hose" : it;
                AdoptRun();
                AppHost.Current.Bridge.IniLoaded -= OnIniLoaded;
                AppHost.Current.Bridge.IniLoaded += OnIniLoaded;
                ExpHead.TabClicked += OnExpTab;
                _expHead?.Dispose();
                _expHead = ExpHeadBinder.Attach(ExpHead, _expItem, "run");
            };
            Unloaded += (_, _) =>
            {
                _ui.Stop();
                // 只摘自己挂的那个口子，别的页面接管了就不动。
                if (AppHost.Current.Bridge.RowTap == OnRowOfMain) AppHost.Current.Bridge.RowTap = null;
                AppHost.Current.Bridge.IniLoaded -= OnIniLoaded;
                ExpHead.TabClicked -= OnExpTab;
                _expHead?.Dispose();
                _expHead = null;
            };
            _ui.Tick += Tick;
        }

        /// <summary>运行页的样品名称跟这条试验实例走（导航带了 run= 就按编号取，否则取进行中/草稿那条）。</summary>
        private void AdoptRun()
        {
            var runs = AppHost.Current.Runs;
            var runId = AppHost.Current.Nav.Get("run");
            var run = string.IsNullOrEmpty(runId)
                ? runs.Current
                : runs.Items.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.Ordinal));
            if (run is null || string.IsNullOrWhiteSpace(run.Sample)) return;
            AppHost.Current.Env.BasicInfo.SampleName = run.Sample;
        }

        private void OnIniLoaded() => AdoptRun();

        /// <summary>页头卡四个页签：信息 / 定位 / 运行 / 结果（结果页下一批接入，本批只提示）。</summary>
        private void OnExpTab(object? sender, string tab)
            => ExpHeadBinder.Navigate(this, tab, _expItem, "PageSampleRun");

        /// <summary>每秒一条全过程行（任何燃烧段都有）：只认 MAIN，别的流程的包不进这个看板。</summary>
        private void OnRowOfMain(string flow, SampleRow row)
        {
            if (string.Equals(flow, FlowId, StringComparison.OrdinalIgnoreCase)) _stage.Sample(row);
        }

        private void Tick(object? sender, EventArgs e)
        {
            if (!IsLoaded) return;
            // 顶部那排数字是现场实时值（T1~T7），跟试验有没有开始、走到哪一段都无关。
            var vm = DataContext as FlowPageVm;
            if (vm is not null)
            {
                var live = vm.Live;
                // 样品段那三张小图要的进出口压力/温度、流量也一起喂。
                _stage.FeedLive(live.PlcOk, live.T1, live.T2, live.T3, live.T4, live.T5, live.T6, live.T7,
                                live.TrendP, live.TrendPOut, live.TrendT, live.TrendTOut, live.TrendF);
            }
            _stage.ApplySnapshot(AppHost.Current.Engine.GetState(FlowId));
            // 重新开始：只有流程停止/结束/待机时才可点（运行中用不了）。
            var phase = AppHost.Current.Engine.GetState(FlowId).Phase;
            RestartBtn.IsEnabled = phase is not (TestFlowPhase.Running or TestFlowPhase.Stopping);
            StageChart.Visibility = _stage.ChartVisible ? Visibility.Visible : Visibility.Collapsed;
            // 待机/预热/样品段没有单张曲线，整块曲线框一起收起来，只留上面那排大字号实时值。
            ChartBox.Visibility = StageChart.Visibility;
            if (_stage.ChartVisible) StageChart.Render(_stage.Series, _stage.ChartUnit, _stage.BandLow, _stage.BandHigh);

            // 样品段换成三张小图：压力、温度各两条线，流量一条线，各自一根 Y 轴。
            SampleCharts.Visibility = _stage.SampleChartsVisible ? Visibility.Visible : Visibility.Collapsed;
            if (_stage.SampleChartsVisible)
            {
                PressureChart.Render(_stage.PressureSeries, "bar", null, null);
                TempChart.Render(_stage.TempSeries, "℃", null, null);
                FlowChart.Render(_stage.FlowSeries, "L/min", null, null);
            }
            RefreshOutputs();
        }

        /// <summary>
        /// 三个动作按钮的文字 = DM001A 号回读的当前状态：通 → “×× 开”，断 → “×× 关”。
        /// 点击时按回读决定发开还是发关（见 FlowTestPageBase 的 *Toggle）。
        /// </summary>
        private void RefreshOutputs()
        {
            var s = AppHost.Current.Status;
            SetOutput(GasBtn, s.Out1, "供气");
            SetOutput(IgniteBtn, s.Out2, "点火");
            SetOutput(OilBtn, s.Out3, "喷油");
        }

        private static void SetOutput(Button b, bool on, string name)
        {
            // 原型是“开关条 + 名称”：按钮里只放名称，通/断由 Tag="on"/"off" 驱动模板换色和滑块位置。
            b.Content = name;
            b.Tag = on ? "on" : "off";
        }

        protected override void OnPageLoaded(FlowPageVm page)
        {
            // 试验边界条件十项只在第一次进页面时从 WPF 自己的 Ui\config\IniSetting.ini 取初值；
            // 之后以现场手填为准，C++ 的 ini 快照不再回写这些框。
            if (!string.IsNullOrWhiteSpace(page.Cond.BC1)) return;
            // 三项试验页共用这一份边界条件，载入/保存都走 Services.TestConditions。
            TestConditions.LoadInto(page.Cond);
        }

        protected override void OnConditionsSaved(FlowPageVm page)
        {
            // 样品段时长只存 SCANSHUC40（秒）；基本信息页的“防火时间 s”同步成同一个秒数。
            // TestMinutes 是 SampleSeconds 的分钟视图，setter 里已自动同步，不再落 ini。
            AppHost.Current.Env.BasicInfo.FireSeconds = page.Cond.SampleSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        protected override void OpenReportTarget(FlowPageVm page)
        {
            var ok = ReportService.OpenFolder(ReportService.ReportDir, out var detail);
            AppHost.Current.Status.AppendLog(ok ? "已打开检测报告目录：" + detail : "打开检测报告目录失败：" + detail);
        }

        /// <summary>
        /// 原型 exp/run 的「重新开始」：流程停止或结束后才可点。
        /// 口径（用户 2026-12-23 定）：只把阶段与步骤归位，不清试验数据、不发任何 PLC；
        /// 数据表与已导出的报告都不动，重开一轮由「开始试验」负责。
        /// </summary>
        private void RestartUi(object s, RoutedEventArgs e)
        {
            var phase = AppHost.Current.Engine.GetState(FlowId).Phase;
            if (phase is TestFlowPhase.Running or TestFlowPhase.Stopping)
            {
                AppHost.Current.Status.AppendLog("流程运行中，重新开始不可用：先停止，再重新开始。");
                return;
            }
            _stage.ResetStage();
            Tick(null, EventArgs.Empty);
            AppHost.Current.Status.AppendLog("界面已归位：阶段回到温度段、步骤回到第 1 步（未动试验数据、未发 PLC）。");
        }
    }
}
