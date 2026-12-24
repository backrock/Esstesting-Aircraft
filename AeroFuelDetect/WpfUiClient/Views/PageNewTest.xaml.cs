using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 新建试验（原型 new）：6 张类型卡片单选 + 下一步/取消。
    /// 旧工程 Form6 只有「动力软管组件 2」一个真实入口，其余类型没有对应页面，
    /// 所以选中它们时只保留界面入口、把「下一步」置灰并给提示；真正能往下走的仍是 hose2。
    /// 选中的类型随 item 参数带进后续页面（信息页/运行页读的是同一份 ini 条件）。
    /// </summary>
    public partial class PageNewTest : Page
    {
        private string _item = "hose2";

        public PageNewTest()
        {
            InitializeComponent();
            Loaded += (s, e) => Apply(_item);
        }

        private void OnPick(object s, RoutedEventArgs e)
        {
            if (s is FrameworkElement el && el.Tag is string tag) Apply(tag);
        }

        private void Apply(string tag)
        {
            _item = tag;
            // IsChecked="True" 写在 XAML 里，InitializeComponent 期间就会触发 Checked：
            // 那时后面的按钮和提示还没构造出来，先跳过，Loaded 里会再调一次。
            if (NextBtn is null || TypeHint is null) return;
            var usable = tag == "hose2";
            NextBtn.IsEnabled = usable;
            TypeHint.Visibility = usable ? Visibility.Collapsed : Visibility.Visible;
        }

        private void GoNext(object s, RoutedEventArgs e)
            => AppHost.Current.Nav.Go(this, "PageBasicInfo", "item=" + _item);

        private void Cancel(object s, RoutedEventArgs e)
            => AppHost.Current.Nav.Go(this, "PageRunList");
    }
}
