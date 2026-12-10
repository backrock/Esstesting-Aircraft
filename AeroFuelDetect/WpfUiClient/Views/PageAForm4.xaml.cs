using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>Original AForm4: the eight category entry menu of Aircraft-Motis.</summary>
    public partial class PageAForm4 : Page
    {
        public PageAForm4() => InitializeComponent();

        private void GoFuelImpact(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm6");
        private void GoForm8A(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm1B", "item=hose2");
        private void GoForm8E(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm1D", "item=hose2");
        private void GoForm8F(object s, RoutedEventArgs e)
        {
            // 报告查询：程序的检测报告固定写在 ReportDir（Ui\data\RYREPT2），直接开这个目录，不判断内容。
            try
            {
                var ok = Services.ReportService.OpenFolder(Services.ReportService.ReportDir, out var detail);
                if (DataContext is ViewModels.MainViewModel vm)
                    vm.AppendLog((ok ? "已打开检测报告目录：" : "打开检测报告目录失败：") + detail);
                if (!ok) Nav.Host?.ShowMessage("打开检测报告目录失败：" + detail);
            }
            catch (System.Exception ex)
            {
                Nav.Host?.ShowMessage("打开检测报告目录失败：" + ex.Message);
            }
        }
        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageStatus");

        private void GoExit(object s, RoutedEventArgs e) => Application.Current.Shutdown();
    }
}
