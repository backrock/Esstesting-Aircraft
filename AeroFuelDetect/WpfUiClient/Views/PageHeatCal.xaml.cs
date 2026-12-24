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
    /// 热流校准（独立流程 HEAT，独立数据表 HeatRows）。
    /// 一条流程只有热流一段：预燃 → 定位 → 等百位到位 → 热流燃烧计时 → 结束（不回原点）。
    /// 页面壳子（按钮 / 回原点 / 开始试验 / 边界条件 / 自动导出）都在 FlowTestPageBase；本页只声明自己的差异。
    ///
    /// 2026-12-24 界面改版（对齐原型 calPage，与热电偶校准页同一套）：
    ///   - 采集表去掉，只留「实时读数 + 曲线」；HeatRows 仍在后台累积，导出与报告完全不受影响；
    ///   - 供气/点火/喷油并成三个开关（按钮文字=回读状态，点一下切到相反状态）；
    ///   - 流程时长（预燃等待 / 热流燃烧）挪进头部卡，保存气泡与基类校验逻辑照旧。
    /// </summary>
    public partial class PageHeatCal : FlowTestPageBase
    {
        protected override string FlowId => "HEAT";
        protected override string ViewMode => "heat";
        protected override string SelfName => "热流校准";
        protected override string OtherName => "另一条试验流程";
        protected override string StartHint =>
            "定位到位后按秒记录水温 / 水流量 / 热流速率 / 热通量 / 流体参数（全程进 RYDATA）；燃烧满 120 秒才进表格，段末出热流校准报告（进口 / 出口水温两条曲线）。";

        /// <summary>本页表格控件已去掉，贴底逻辑自动失效（数据仍在 Flows.HeatRows 里累积）。</summary>
        protected override DataGrid? FlowGrid => null;
        protected override TextBlock ConditionsText => CondResult;
        // 保存结果气泡：文字在气泡里，不占行内布局，按钮不会被挤动。
        protected override System.Windows.Controls.Primitives.Popup? ConditionsToast => CondToast;
        protected override ObservableCollection<SampleRow> RowsOf(FlowPageVm page) => page.Flows.HeatRows;

        /// <summary>阶段看板：本页自己的，1 秒按流程快照换段、按每秒整行喂曲线。</summary>
        private readonly StageBoardViewModel _stage = new();

        private readonly DispatcherTimer _ui = new() { Interval = TimeSpan.FromSeconds(1) };

        public PageHeatCal()
        {
            InitializeComponent();
            // 本页只持自己的页面 VM（引用五个窄模型）。
            DataContext = new FlowPageVm(AppHost.Current.Live, AppHost.Current.AvgHeat, AppHost.Current.TopHeat,
                                         AppHost.Current.Cond, AppHost.Current.Flows, AppHost.Current.Status)
            {
                // 本页“读取设备数据”只认热流校准自己的试验：别的试验在跑就显示占位横杠。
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
                AppHost.Current.Bridge.RowTap = OnRowOfHeat;
                RefreshOutputs();
                Tick(null, EventArgs.Empty);
                _ui.Start();
            };
            Unloaded += (_, _) =>
            {
                _ui.Stop();
                // 只摘自己挂的那个口子，别的页面接管了就不动。
                if (AppHost.Current.Bridge.RowTap == OnRowOfHeat) AppHost.Current.Bridge.RowTap = null;
            };
            _ui.Tick += Tick;
        }

        /// <summary>每秒一条全过程行（任何燃烧段都有）：只认 HEAT，别的流程的包不进这个看板。</summary>
        private void OnRowOfHeat(string flow, SampleRow row)
        {
            if (string.Equals(flow, FlowId, StringComparison.OrdinalIgnoreCase)) _stage.Sample(row);
        }

        private void Tick(object? sender, EventArgs e)
        {
            if (!IsLoaded) return;
            // 顶部那排数字是现场实时值（水温 / 水流量 / 热流），跟试验有没有开始、走到哪一段都无关。
            var vm = DataContext as FlowPageVm;
            if (vm is not null)
            {
                var live = vm.Live;
                _stage.FeedLive(live.PlcOk, live.T1, live.T2, live.T3, live.T4, live.T5, live.T6, live.T7,
                                live.TrendP, live.TrendPOut, live.TrendT, live.TrendTOut, live.TrendF);
            }
            _stage.ApplySnapshot(AppHost.Current.Engine.GetState(FlowId));
            // 两张曲线卡常显（跟原型一致：待机也留完整空坐标系，页面版式不跳动）；
            // 没有数据时由控件自己画“等待本段数据”，不再叠一层提示文字。
            // 热流速率 W / 热通量 kW/m² 单位不同，各自一张，各喂各自的缓冲。
            HeatRateChart.Render(_stage.HeatRateSeries, "W");
            HeatFluxChart.Render(_stage.HeatFluxSeries, "kW/m²");
            RefreshOutputs();
            // 头部卡的样品名称标签：样品名称是样品属性（不是试验类型），改了信息页这里跟着变。
            var name = AppHost.Current.Env.BasicInfo.SampleName;
            SampleTag.Text = string.IsNullOrWhiteSpace(name) ? "未填样品名称" : name;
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
            AppHost.Current.Status.AppendLog(ok ? "已打开热流校准报告目录：" + detail : "打开报告目录失败：" + detail);
        }
    }
}
