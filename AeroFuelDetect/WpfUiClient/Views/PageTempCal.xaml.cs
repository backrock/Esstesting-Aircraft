using System.Collections.ObjectModel;
using System.Windows.Controls;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;
using WpfAppUI.ViewModels.Pages;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 热电偶校准（独立流程 TEMP，独立数据表 TempRows）。
    /// 一条流程只有热电偶一段：预燃 → 0096 定位 → 等十位到位 → 热电偶燃烧计时 → 结束（不回原点）。
    /// 页面壳子（按钮 / 回原点 / 开始试验 / 边界条件 / 贴底）都在 FlowTestPageBase；本页只声明自己的差异。
    /// </summary>
    public partial class PageTempCal : FlowTestPageBase
    {
        protected override string FlowId => "TEMP";
        protected override string ViewMode => "temp";
        protected override string SelfName => "热电偶校准";
        protected override string OtherName => "另一条试验流程";
        protected override string StartHint =>
            "定位到位后按秒记录热电偶数据（全程进 RYDATA）；燃烧满 120 秒才进表格，燃烧结束或手停时结算热电偶平均值并出检测报告。";

        protected override DataGrid FlowGrid => SampleGrid;
        protected override TextBlock ConditionsText => CondResult;
        // 保存结果气泡：文字在气泡里，不占行内布局，按钮不会被挤动。
        protected override System.Windows.Controls.Primitives.Popup? ConditionsToast => CondToast;
        protected override ObservableCollection<SampleRow> RowsOf(FlowPageVm page) => page.Flows.TempRows;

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
