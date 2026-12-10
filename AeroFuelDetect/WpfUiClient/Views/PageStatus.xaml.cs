using System.Windows;
using System.Windows.Controls;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 设备状态页（启动默认页）：只做展示，所有数据靠 MainViewModel 的绑定推过来。
    /// 页面里出现 COM1/COM2 两段，分别是模拟量总线（Modbus RTU）与 PLC（Host Link），
    /// 两套协议两条串口，互不干扰；数值口径与日志一致，地址一律 16 进制。
    /// 本页不发任何指令，所以没有按钮处理逻辑。
    /// </summary>
    public partial class PageStatus : Page
    {
        public PageStatus()
        {
            InitializeComponent();
        }
    }
}
