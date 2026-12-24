using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 新建试验（原型 new）：试验样品卡片单选 + 下一步/取消。
    /// 这里选的是**样品名称**（动力软管组件 / 动力火焰穿透 / 航空座椅垫 / 镁合金座椅 / 货舱衬垫 / 隔音隔热抗烧穿）。
    /// 选完下一步进信息页，并把样品名称直接填进信息页的「样品名称」，不再往校准页分流：
    /// 热电偶校准、热流校准是左侧菜单的独立入口，不在这页建。
    /// </summary>
    public partial class PageNewTest : Page
    {
        private const string DefaultItem = "hose2";
        private string _sample = "动力软管组件";

        public PageNewTest()
        {
            InitializeComponent();
        }

        private void OnPick(object s, RoutedEventArgs e)
        {
            // IsChecked="True" 写在 XAML 上，构造期间就会触发一次：那时按钮还没建出来，先判空。
            if (s is FrameworkElement el && el.Tag is string tag && !string.IsNullOrWhiteSpace(tag)) _sample = tag;
            Sync();
        }

        private void Sync()
        {
            if (NextBtn is null) return;
            NextBtn.Content = "下一步：填写基本信息";
        }

        private void GoNext(object s, RoutedEventArgs e)
        {
            // 样品名称跟着试验走：先写进基本信息，信息页打开就是这个名字（用户口径：样品测试都带样品名称）。
            AppHost.Current.Env.BasicInfo.SampleName = _sample;
            AppHost.Current.Nav.Go(this, "PageBasicInfo", "item=" + DefaultItem);
        }

        private void Cancel(object s, RoutedEventArgs e)
            => AppHost.Current.Nav.Go(this, "PageRunList");
    }
}
