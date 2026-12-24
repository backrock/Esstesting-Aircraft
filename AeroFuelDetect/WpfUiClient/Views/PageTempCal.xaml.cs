using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;
using WpfAppUI.ViewModels.Pages;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 热电偶校准（独立流程 TEMP，独立数据表 TempRows）。
    /// 一条流程只有热电偶一段：预燃 → 定位 → 等十位到位 → 热电偶燃烧计时 → 结束（不回原点）。
    /// 页面壳子（按钮 / 回原点 / 开始试验 / 边界条件 / 自动导出）都在 FlowTestPageBase；本页只声明自己的差异。
    ///
    /// 2026-12-24 界面改版（对齐原型 calPage，热流校准页同一套）：
    ///   - 采集表去掉，只留「实时读数 + 七路曲线」；TempRows 仍在后台累积，导出与报告完全不受影响；
    ///   - 供气/点火/喷油并成三个开关（按钮文字=回读状态，点一下切到相反状态）；
    ///   - 流程时长（预燃等待 / 热电偶燃烧）挪进头部卡，保存气泡与基类校验逻辑照旧。
    /// </summary>
    public partial class PageTempCal : FlowTestPageBase
    {
        protected override string FlowId => "TEMP";
        protected override string ViewMode => "temp";
        protected override string SelfName => "热电偶校准";
        protected override string OtherName => "另一条试验流程";
        protected override string StartHint =>
            "定位到位后按秒记录热电偶数据（全程进 RYDATA）；燃烧满 120 秒才进表格，燃烧结束或手停时结算热电偶平均值并出检测报告。";

        /// <summary>本页表格控件已去掉，贴底逻辑自动失效（数据仍在 Flows.TempRows 里累积）。</summary>
        protected override DataGrid? FlowGrid => null;
        protected override TextBlock ConditionsText => CondResult;
        // 保存结果气泡：文字在气泡里，不占行内布局，按钮不会被挤动。
        protected override System.Windows.Controls.Primitives.Popup? ConditionsToast => CondToast;
        protected override ObservableCollection<SampleRow> RowsOf(FlowPageVm page) => page.Flows.TempRows;

        /// <summary>阶段看板：本页自己的，1 秒按流程快照换段、按每秒整行喂曲线。</summary>
        private readonly StageBoardViewModel _stage = new();

        private readonly DispatcherTimer _ui = new() { Interval = TimeSpan.FromSeconds(1) };

        public PageTempCal()
        {
            InitializeComponent();
            // 本页只持自己的页面 VM（引用五个窄模型）。
            DataContext = new FlowPageVm(AppHost.Current.Live, AppHost.Current.AvgTemp, AppHost.Current.TopTemp,
                                         AppHost.Current.Cond, AppHost.Current.Flows, AppHost.Current.Status)
            {
                // 本页“读取设备数据”只认热电偶校准自己的试验：别的试验在跑就显示 "--"。
                Gated = new GatedLiveView(AppHost.Current.Live, () =>
                {
                    var st = AppHost.Current.Engine.GetState(FlowId);
                    return st.Phase is TestFlowPhase.Running or TestFlowPhase.Stopping;
                }),
                Stage = _stage
            };
            HookPageLifecycle();

            Loaded += (_, _) =>
            {
                AppHost.Current.Bridge.RowTap = OnRowOfTemp;
                RefreshOutputs();
                Tick(null, EventArgs.Empty);
                _ui.Start();
            };
            Unloaded += (_, _) =>
            {
                _ui.Stop();
                // 只摘自己挂的那个口子，别的页面接管了就不动。
                if (AppHost.Current.Bridge.RowTap == OnRowOfTemp) AppHost.Current.Bridge.RowTap = null;
            };
            _ui.Tick += Tick;
        }

        /// <summary>每秒一条全过程行（任何燃烧段都有）：只认 TEMP，别的流程的包不进这个看板。</summary>
        private void OnRowOfTemp(string flow, SampleRow row)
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
                _stage.FeedLive(live.PlcOk, live.T1, live.T2, live.T3, live.T4, live.T5, live.T6, live.T7,
                                live.TrendP, live.TrendPOut, live.TrendT, live.TrendTOut, live.TrendF);
            }
            _stage.ApplySnapshot(AppHost.Current.Engine.GetState(FlowId));
            // 曲线框常显（跟原型一致：待机也留一块空的坐标系，页面版式不跳动）；
            // 待机/预热只是没有曲线内容，控件本身照旧渲染。
            StageChart.Visibility = _stage.ChartVisible ? Visibility.Visible : Visibility.Collapsed;
            ChartHint.Visibility = _stage.ChartVisible ? Visibility.Collapsed : Visibility.Visible;
            if (_stage.ChartVisible) StageChart.Render(_stage.Series, _stage.ChartUnit, _stage.BandLow, _stage.BandHigh);
            RefreshOutputs();
        }

        /// <summary>
        /// 三个动作按钮的文字 = 回读的当前状态，通 → 开关条点亮。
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
            b.Content = name;
            b.Tag = on ? "on" : "off";
        }

        protected override void OpenReportTarget(FlowPageVm page)
        {
            var ok = ReportService.OpenFolder(ReportService.ReportDir, out var detail);
            AppHost.Current.Status.AppendLog(ok ? "已打开热电偶校准报告目录：" + detail : "打开报告目录失败：" + detail);
        }
    }
}
