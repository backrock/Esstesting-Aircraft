using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Localization;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 设备状态页（启动默认页）：只做展示，数据靠本页 StatusPageVm（Live + Status）的绑定推过来。
    /// 本页三段：通讯链路（PLC 三态 / Modbus 在线 / COM1 预留）、界面设置（语言与主题，原本在顶栏）、
    /// PLC Host-Link 原始应答与运行日志。
    /// 采集值（温度/压力/流量）别的页面已经显示，这里不重复；到位灯与输出去回读在底栏。
    /// 除语言/主题外本页不发任何指令，也不写任何寄存器。
    /// </summary>
    public partial class PageStatus : Page
    {
        // 页面只持自己的 VM，运行时数据从 AppHost 的窄模型取，不再直接读窗口数据。
        private readonly WpfAppUI.ViewModels.Pages.StatusPageVm _state;

        // 初始化语言下拉时先按当前语言选中，这一下不能当成用户切换（否则会白跑一次 Lang.Set）。
        private bool _langReady;

        public PageStatus()
        {
            InitializeComponent();
            // 页面由 Nav 缓存，状态在本页自己的 VM 里，不跨页污染。
            _state = new WpfAppUI.ViewModels.Pages.StatusPageVm(AppHost.Current.Live, AppHost.Current.Status);
            DataContext = _state;
            Loaded += (_, _) =>
            {
                SyncUiControls();
                // 语言下拉是页面上第一个可聚焦控件，导航进来时 WPF 会把它 BringIntoView，
                // 结果整页被滚到中间、顶部的「通讯链路」看不见。进页后强制回顶。
                Dispatcher.BeginInvoke(new System.Action(() => RootScroll.ScrollToTop()),
                                       System.Windows.Threading.DispatcherPriority.Background);
            };
        }

        /// <summary>把语言下拉与主题提示对齐到当前实际状态（进页时、切回来时都走一遍）。</summary>
        private void SyncUiControls()
        {
            _langReady = false;
            LangBox.SelectedIndex = Lang.IsEnglish ? 1 : 0;
            _langReady = true;
            UpdateThemeNow();
        }

        private void UpdateThemeNow()
        {
            var dark = AppHost.Current.Theme.Current == "Dark";
            ThemeNow.Text = Lang.Pick($"当前：{(dark ? "深色" : "浅色")}",
                                      $"Current: {(dark ? "Dark" : "Light")}");
        }

        private void LangChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_langReady) return;
            var tag = (LangBox.SelectedItem as ComboBoxItem)?.Tag as string;
            // Lang.Set 自身会触发 Lang.Changed，顶栏与各页的刷新由 MainWindow 里挂的那一处统一做。
            Lang.Set(tag == "En" ? UiLang.En : UiLang.Zh);
        }

        private void BtnLightTheme(object sender, RoutedEventArgs e)
        {
            AppHost.Current.Theme.ApplyTheme("Light");
            UpdateThemeNow();
        }

        private void BtnDarkTheme(object sender, RoutedEventArgs e)
        {
            AppHost.Current.Theme.ApplyTheme("Dark");
            UpdateThemeNow();
        }

        // 日志每追加一批就滚到最后一行：现场盯着看时永远是最新几行，不用手动往下拖。
        private void OnLogTextChanged(object sender, TextChangedEventArgs e)
        {
            if (sender is TextBox box) box.ScrollToEnd();
        }

        // 切回本页时先把滚动条放到底部，再按新行继续跟随。
        private void OnLogLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox box) box.ScrollToEnd();
        }
    }
}
