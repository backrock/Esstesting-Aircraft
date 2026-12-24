using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>Original Form6: the fuel flame impact category list (7 items + back).
    /// 中文补充：旧工程 Form6 只有「动力软管组件 2」一个真实入口，其余类型没有任何
    /// Show 调用、永远点不到，所以这里虽然列了 7 项，实际可用的是 hose2；
    /// 选中的类别通过 item 查询参数带进 Form1A 子菜单，并同步到页头、面包屑和导航树。</summary>
    public partial class PageNewTest : Page
    {
        // 页面只持自己的 VM，运行时数据从 AppHost 的窄模型取，不再直接读窗口数据。
        public PageNewTest()
        {
            InitializeComponent();
        }

        // Each list item opens the same 1A sub menu; the chosen category is carried
        // in the query and shown in the header, on the breadcrumb and in the tree.
        private void Pick(object s, RoutedEventArgs e)
        {
            var key = (s as FrameworkElement)?.Tag as string ?? "hose";
            HeadText.Text = Lang.Key("nav." + key);
            AppHost.Current.Nav.Go(this, "PageRunList", "item=" + key);
        }

        private void GoBack(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageDashboard");
    }
}





