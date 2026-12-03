using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>Original Form1B: 测试基本信息, filled from the real IniSetting.ini.</summary>
    public partial class PageForm1B : Page
    {
        public PageForm1B()
        {
            InitializeComponent();
            Loaded += (_, _) => { var it = Nav.Get("item"); _item = string.IsNullOrEmpty(it) ? "hose" : it; };
        }

        private string _item = "hose";

        private void Save(object s, RoutedEventArgs e)
        {
            if (DataContext is ViewModels.MainViewModel vm)
                vm.AppendLog("Form1B 保存：待接入 IniSetting.ini 回写（C++ 侧实现）");
            Nav.Toast(Localization.Lang.IsEnglish
                ? "Save: write-back to IniSetting.ini is not wired yet (placeholder)."
                : "保存：IniSetting.ini 回写尚未接入，此按钮为占位。");
        }

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm1A", "item=" + _item);
    }
}
