using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// Operation page (original Form1D). Contains NO protocol knowledge: it only names
    /// the action. Register addresses, values, frames and side effects (stop session,
    /// abort sequence, ...) are decided by the C++ engine in CommonLib.dll.
    /// </summary>
    public partial class PageOperation : Page
    {
        public PageOperation()
        {
            InitializeComponent();
        }

        private MainViewModel? Vm => DataContext as MainViewModel;

        private void SendAct(string act)
        {
            var ok = CoreApi.Action(act, null, out var detail);
            Vm?.AppendLog(ok ? $"下发动作 {act}：{detail}" : $"下发动作 {act} 失败：{detail}");
        }

        private void BtnStartTest_Click(object sender, RoutedEventArgs e)
        {
            var ok = CoreApi.StartTest(out var detail);
            Vm?.AppendLog(ok ? $"开始试验（会话 / CSV / 时序由 C++ 执行）：{detail}" : $"开始试验失败：{detail}");
        }

        private void BtnStopTest_Click(object sender, RoutedEventArgs e)
        {
            var ok = CoreApi.StopTest(out var detail);
            Vm?.AppendLog(ok ? $"停止试验：{detail}" : $"停止试验失败：{detail}");
        }

        private void BtnOut1On_Click(object sender, RoutedEventArgs e) => SendAct("OUT1_ON");
        private void BtnOut1Off_Click(object sender, RoutedEventArgs e) => SendAct("OUT1_OFF");

        private void BtnOut2On_Click(object sender, RoutedEventArgs e) => SendAct("OUT2_ON");
        private void BtnOut2Off_Click(object sender, RoutedEventArgs e) => SendAct("OUT2_OFF");

        private void BtnOut3On_Click(object sender, RoutedEventArgs e) => SendAct("OUT3_ON");
        private void BtnOut3Off_Click(object sender, RoutedEventArgs e) => SendAct("OUT3_OFF");

        private void BtnModeTempCal_Click(object sender, RoutedEventArgs e) => SendAct("MODE_TEMP_CAL");
        private void BtnModeHeatCal_Click(object sender, RoutedEventArgs e) => SendAct("MODE_HEAT_CAL");
        private void BtnModeSampleTest_Click(object sender, RoutedEventArgs e) => SendAct("MODE_SAMPLE_TEST");
    }
}
