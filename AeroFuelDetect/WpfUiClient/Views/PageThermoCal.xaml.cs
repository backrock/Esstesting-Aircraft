using System.Collections.ObjectModel;
using System.Windows.Controls;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;
using WpfAppUI.ViewModels.Pages;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 校准测试（热电偶 + 热流合并）：一条 CAL 流程、一张 CalRows 表、cal 报告口径。
    /// 热电偶段烧完弹窗问「继续热流校准 / 回原点」，选继续就跑热流段，跑完自动回原点。
    /// 页面壳子（按钮/回原点/开始试验/边界条件/贴底）都在 FlowTestPageBase；本页只声明自己的差异。
    ///
    /// 「继续热流校准 / 回原点」的弹窗在 MainWindow（全工程只订阅一次），不挂在本页：
    /// 页面每次导航都 new 实例，旧实例不退订就会弹两个框。
    /// </summary>
    public partial class PageThermoCal : FlowTestPageBase
    {
        protected override string FlowId => "CAL";
        protected override string ViewMode => "cal";
        protected override string SelfName => "热电偶校准";
        protected override string OtherName => "样品测试";
        protected override string StartHint =>
            "定位到位后按秒记录整表数据（热电偶段 / 热流段同一张表，中间插分隔行）；回原点或关火后自动导出数据表 + 检测报告。";

        protected override DataGrid FlowGrid => SampleGrid;
        protected override TextBlock ConditionsText => CondResult;
        // 保存结果气泡：文字在气泡里，不占行内布局，按钮不会被挤动。
        protected override System.Windows.Controls.Primitives.Popup? ConditionsToast => CondToast;
        protected override ObservableCollection<SampleRow> RowsOf(FlowPageVm page) => page.Flows.CalRows;

        public PageThermoCal()
        {
            InitializeComponent();
            // 本页只持自己的页面 VM（引用五个窄模型），不再有外壳 VM。
            DataContext = new FlowPageVm(AppHost.Current.Live, AppHost.Current.AvgCal, AppHost.Current.TopCal, AppHost.Current.Cond,
                                              AppHost.Current.Flows, AppHost.Current.Status);
            HookPageLifecycle();
        }

        protected override void OpenReportTarget(FlowPageVm page)
        {
            var ok = ReportService.OpenFolder(ReportService.ReportDir, out var detail);
            AppHost.Current.Status.AppendLog(ok ? "已打开数据表目录：" + detail : "打开数据表目录失败：" + detail);
        }
    }
}


