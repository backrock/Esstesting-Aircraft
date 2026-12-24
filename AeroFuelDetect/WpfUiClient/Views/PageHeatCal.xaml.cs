using System.Collections.ObjectModel;
using System.Windows.Controls;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;
using WpfAppUI.ViewModels.Pages;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 热流校准（独立流程 HEAT，独立数据表 HeatRows）。
    /// 一条流程只有热流一段：预燃 → 0097 定位 → 等百位到位 → 热流燃烧计时 → 结束（不回原点）。
    /// 本页数据与报告都不含热电偶：只有进 / 出口水温、水流量、热流速率、热通量、流体压力 / 温度 / 流量。
    /// </summary>
    public partial class PageHeatCal : FlowTestPageBase
    {
        protected override string FlowId => "HEAT";
        protected override string ViewMode => "heat";
        protected override string SelfName => "热流校准";
        protected override string OtherName => "另一条试验流程";
        protected override string StartHint =>
            "定位到位后按秒记录水温 / 水流量 / 热流速率 / 热通量 / 流体参数（全程进 RYDATA）；燃烧满 120 秒才进表格，段末出热流校准报告（进口 / 出口水温两条曲线）。";

        protected override DataGrid FlowGrid => SampleGrid;
        protected override TextBlock ConditionsText => CondResult;
        protected override System.Windows.Controls.Primitives.Popup? ConditionsToast => CondToast;
        protected override ObservableCollection<SampleRow> RowsOf(FlowPageVm page) => page.Flows.HeatRows;

        public PageHeatCal()
        {
            InitializeComponent();
            DataContext = new FlowPageVm(AppHost.Current.Live, AppHost.Current.AvgHeat, AppHost.Current.TopHeat,
                                         AppHost.Current.Cond, AppHost.Current.Flows, AppHost.Current.Status)
            {
                // 本页“读取设备数据”只认热流校准自己的试验：别的试验在跑就显示 "--"。
                Gated = new GatedLiveView(AppHost.Current.Live, () =>
                {
                    var st = AppHost.Current.Engine.GetState(FlowId);
                    return st.Phase is TestFlowPhase.Running or TestFlowPhase.Stopping;
                })
            };
            HookPageLifecycle();
        }

        protected override void OpenReportTarget(FlowPageVm page)
        {
            var ok = ReportService.OpenFolder(ReportService.ReportDir, out var detail);
            AppHost.Current.Status.AppendLog(ok ? "已打开数据表目录：" + detail : "打开数据表目录失败：" + detail);
        }
    }
}
