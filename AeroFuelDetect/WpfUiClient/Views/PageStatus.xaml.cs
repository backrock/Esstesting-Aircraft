using System.Windows;
using System.Windows.Controls;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 设备状态页（启动默认页）：只做展示，所有数据靠本页 StatusPageVm（Live + Status）的绑定推过来。
    /// 页面里出现 COM1/COM2 两段，分别是模拟量总线（Modbus RTU）与 PLC（Host Link），
    /// 两套协议两条串口，互不干扰；数值口径与日志一致，地址一律 16 进制。
    /// 本页不发任何指令，所以没有按钮处理逻辑。
    /// </summary>
    public partial class PageStatus : Page
    {
        // 页面只持自己的 VM，运行时数据从 AppHost 的窄模型取，不再直接读窗口数据。
        private readonly WpfAppUI.ViewModels.Pages.StatusPageVm _state;
        
        public PageStatus()
        {
            InitializeComponent();
            // 页面由 Nav 缓存，状态在本页自己的 VM 里，不跨页污染。
            _state = new WpfAppUI.ViewModels.Pages.StatusPageVm(AppHost.Current.Live, AppHost.Current.Status);
            DataContext = _state;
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




