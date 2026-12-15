using System;
using System.Collections.ObjectModel;
using System.Windows.Controls;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;
using WpfAppUI.ViewModels.Pages;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 样品测试（旧 Form1D）：一条 MAIN 流程、一张 SampleRows 表、sample 报告口径。
    /// 页面壳子（按钮/回原点/开始试验/边界条件/贴底）都在 FlowTestPageBase；本页只声明自己的差异。
    ///
    /// 表格（SampleGrid）的规则：
    ///   - 行由 CoreBridge 按秒生成（只在流程定义的 RecordSteps 段），本页被动接收；
    ///   - 新增行时自动 ScrollIntoView 到最后一行（进度条/最新数据始终在最底部）；
    ///   - 段与段之间插一行文字分隔（IsNote=true 的橙底加粗行），不参与平均值；
    ///   - 「查看报告」只打开固定的报告目录（ReportService.ReportDir），不判断有没有报告。
    /// </summary>
    public partial class PageForm1D : FlowTestPageBase
    {
        protected override string FlowId => "MAIN";
        protected override string ViewMode => "sample";
        protected override string SelfName => "样品测试";
        protected override string OtherName => "热电偶校准";
        protected override string StartHint =>
            "到位后开始按秒记录数据；结束（回原点 / 关火）后自动导出数据表 + 检测报告。";

        protected override DataGrid FlowGrid => SampleGrid;
        protected override TextBlock ConditionsText => CondResult;
        // 保存结果气泡：文字在气泡里，不占行内布局，按钮不会被挤动。
        protected override System.Windows.Controls.Primitives.Popup? ConditionsToast => CondToast;
        protected override ObservableCollection<SampleRow> RowsOf(FlowPageVm page) => page.Flows.SampleRows;

        public PageForm1D()
        {
            InitializeComponent();
            // 本页只持自己的页面 VM（引用五个窄模型），不再有外壳 VM。
            DataContext = new FlowPageVm(AppHost.Current.Live, AppHost.Current.AvgMain, AppHost.Current.TopMain,
                                              AppHost.Current.Cond, AppHost.Current.Flows, AppHost.Current.Status);
            HookPageLifecycle();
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
            // 样品段时长对外仍写 SCANSHUC10（分钟），基本信息页那份“防火时间”同步成四舍五入后的分钟数。
            page.Cond.TestMinutes = Math.Max(0, (int)Math.Round(page.Cond.SampleSeconds / 60.0, MidpointRounding.AwayFromZero));
            AppHost.Current.Env.BasicInfo.FireMinutes = page.Cond.TestMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        protected override void OpenReportTarget(FlowPageVm page)
        {
            var ok = ReportService.OpenFolder(ReportService.ReportDir, out var detail);
            AppHost.Current.Status.AppendLog(ok ? "已打开检测报告目录：" + detail : "打开检测报告目录失败：" + detail);
        }
    }
}


