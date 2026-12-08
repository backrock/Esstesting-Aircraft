using System;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>Original Form1A: 基本信息 / 位置定位 / 样品测试 / 报告查询.</summary>
    public partial class PageForm1A : Page
    {
        private readonly string _item;

        public PageForm1A()
        {
            InitializeComponent();
            _item = string.IsNullOrEmpty(Nav.Get("item")) ? "hose" : Nav.Get("item");
            Loaded += (_, _) => { ApplyHead(); Lang.Changed += OnLangChanged; };
            Unloaded += (_, _) => Lang.Changed -= OnLangChanged;
        }

        private void OnLangChanged(object? s, EventArgs e) => ApplyHead();

        private void ApplyHead()
        {
            HeadText.Text = Lang.Key("nav." + _item);
            SubText.Text = Lang.IsEnglish ? "Form 1A - sub menu" : "Form1A - 子菜单";
        }

        private void Go1B(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm1B", "item=" + _item);
        private void Go1C(object s, RoutedEventArgs e) => Nav.Go(this, "PageLocation", "item=" + _item);
        private void Go1D(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm1D", "item=" + _item);
        private void GoThermo(object s, RoutedEventArgs e) => Nav.Go(this, "PageThermoCal", "item=" + _item);
        private void GoHeat(object s, RoutedEventArgs e) => Nav.Go(this, "PageHeatCal", "item=" + _item);
        private void Go8F(object s, RoutedEventArgs e)
        {
            // Report query shares the Form8 host (tab 5). Keep it fail-soft: an
            // exception here used to kill the process, a placeholder page is fine.
            try
            {
                Nav.Go(this, "PageForm8", "tab=5");
            }
            catch (Exception ex)
            {
                Nav.Host?.ShowMessage("报告查询页面打开失败：" + ex.Message);
            }
        }
        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm6");
        private void GoExit(object s, RoutedEventArgs e) => Application.Current.Shutdown();
    }
}
