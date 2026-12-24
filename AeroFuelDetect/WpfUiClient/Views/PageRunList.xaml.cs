using System;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>Original Form1A: 基本信息 / 位置定位 / 样品测试 / 报告查询.
    /// 页头文字按 item 参数（hose2 / insulation …）取 Lang 键，语言切换时重算；
    /// 「报告查询」只打开报告目录（ReportService.ReportDir），不扫描、不判断有无报告。</summary>
    public partial class PageRunList : Page
    {
        // 页面只持自己的 VM，运行时数据从 AppHost 的窄模型取，不再直接读窗口数据。
        private readonly string _item;

        public PageRunList()
        {
            InitializeComponent();
            // 页面由 Nav 缓存，状态在本页自己的 VM 里，不跨页污染。
            _item = string.IsNullOrEmpty(AppHost.Current.Nav.Get("item")) ? "hose" : AppHost.Current.Nav.Get("item");
            Loaded += (_, _) => { ApplyHead(); Lang.Changed += OnLangChanged; };
            Unloaded += (_, _) => Lang.Changed -= OnLangChanged;
        }

        private void OnLangChanged(object? s, EventArgs e) => ApplyHead();

        private void ApplyHead()
        {
            HeadText.Text = Lang.Key("nav." + _item);
            SubText.Text = Lang.IsEnglish ? "Form 1A - sub menu" : "Form1A - 子菜单";
        }

        private void Go1B(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageBasicInfo", "item=" + _item);
        private void Go1C(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageLocation", "item=" + _item);
        private void Go1D(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageSampleRun", "item=" + _item);
        private void GoThermo(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageThermoCal", "item=" + _item);
        private void Go8F(object s, RoutedEventArgs e)
        {
            // 报告查询：检测报告固定写在 ReportDir（Ui\data\RYREPT2），直接开这个目录，不判断内容。
            try
            {
                var ok = Services.ReportService.OpenFolder(Services.ReportService.ReportDir, out var detail);
                if (!ok)
                {
                    AppHost.Current.Nav.Host?.ShowMessage((Lang.IsEnglish ? "Failed to open the report folder: " : "打开检测报告目录失败：") + detail);
                    return;
                }
                AppHost.Current.Status.AppendLog(Lang.IsEnglish ? "Opened the report folder: " + detail : "已打开检测报告目录：" + detail);
            }
            catch (Exception ex)
            {
                AppHost.Current.Nav.Host?.ShowMessage((Lang.IsEnglish ? "Failed to open the report folder: " : "打开检测报告目录失败：") + ex.Message);
            }
        }
        private void GoBack(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageNewTest");
        private void GoExit(object s, RoutedEventArgs e) => Application.Current.Shutdown();
    }
}





