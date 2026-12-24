using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 新建试验（原型 new）：试验类型卡片单选 + 下一步/取消。
    /// 试验类型 = 功能模块三选一：样品测试 / 热电偶校准 / 热流校准，各自接对应的流程页。
    /// 样品名称（动力软管组件这类）不是类型，属于样品测试里的样品属性，在信息页里填。
    /// 下一步按选中类型跳：样品测试 → 信息页，热电偶校准 → 热电偶校准页，热流校准 → 热流校准页。
    /// </summary>
    public partial class PageNewTest : Page
    {
        private const string DefaultItem = "hose2";
        private string _type = "sample";

        public PageNewTest()
        {
            InitializeComponent();
        }

        private void OnPick(object s, RoutedEventArgs e)
        {
            // IsChecked="True" 写在 XAML 上，构造期间就会触发一次：那时按钮还没建出来，先判空。
            if (s is FrameworkElement el && el.Tag is string tag) _type = tag;
            Sync();
        }

        private void Sync()
        {
            if (NextBtn is null) return;
            NextBtn.Content = _type switch
            {
                "tempcal" => "下一步：热电偶校准",
                "heatcal" => "下一步：热流校准",
                _ => "下一步：填写基本信息"
            };
        }

        private void GoNext(object s, RoutedEventArgs e)
        {
            var view = _type switch
            {
                "tempcal" => "PageTempCal",
                "heatcal" => "PageHeatCal",
                _ => "PageBasicInfo"
            };
            AppHost.Current.Nav.Go(this, view, "item=" + DefaultItem);
        }

        private void Cancel(object s, RoutedEventArgs e)
            => AppHost.Current.Nav.Go(this, "PageRunList");
    }
}
