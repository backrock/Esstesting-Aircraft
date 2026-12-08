using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 旧 Form1B：十项测试基本信息。手填，只驻留内存；报告生成时由
    /// ReportService 取 MainViewModel.BasicInfo 传给 make_report.ps1。
    /// 本页不写 IniSetting.ini。
    /// </summary>
    public partial class PageForm1B : Page
    {
        private string _item = "hose";

        public PageForm1B()
        {
            InitializeComponent();
            Loaded += (_, _) => { var it = Nav.Get("item"); _item = string.IsNullOrEmpty(it) ? "hose" : it; };
        }

        private void Save(object s, RoutedEventArgs e)
        {
            if (DataContext is ViewModels.MainViewModel vm)
            {
                SaveHint.Text = "已保存到内存，生成报告时使用。";
                vm.AppendLog("Form1B 基本信息已保存到内存（未写配置文件）。");
            }
        }

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm1A", "item=" + _item);
    }
}
