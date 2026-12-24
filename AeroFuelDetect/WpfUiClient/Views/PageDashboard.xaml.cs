using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>Original AForm4: the eight category entry menu of Aircraft-Motis.</summary>
    public partial class PageDashboard : Page
    {
        // 页面只持自己的 VM，运行时数据从 AppHost 的窄模型取，不再直接读窗口数据。
        public PageDashboard()
        {
            InitializeComponent();
        }

        private void GoFuelImpact(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageNewTest");
        private void GoForm8A(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageBasicInfo", "item=hose2");
        private void GoForm8E(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageSampleRun", "item=hose2");
        private void GoForm8F(object s, RoutedEventArgs e)
        {
            // 报告查询：程序的检测报告固定写在 ReportDir（Ui\data\RYREPT2），直接开这个目录，不判断内容。
            try
            {
                var ok = Services.ReportService.OpenFolder(Services.ReportService.ReportDir, out var detail);
AppHost.Current.Status.AppendLog((ok ? "已打开检测报告目录：" : "打开检测报告目录失败：") + detail);
                if (!ok) AppHost.Current.Nav.Host?.ShowMessage("打开检测报告目录失败：" + detail);
            }
            catch (System.Exception ex)
            {
                AppHost.Current.Nav.Host?.ShowMessage("打开检测报告目录失败：" + ex.Message);
            }
        }
        private void GoBack(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageStatus");

        private void GoExit(object s, RoutedEventArgs e) => Application.Current.Shutdown();
    }
}





